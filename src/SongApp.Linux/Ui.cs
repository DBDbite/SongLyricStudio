using System.IO;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using SongApp;

namespace SongAppLinux;

public sealed class App : Application
{
    public override void Initialize()
    {
        Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }
}

public sealed class MainWindow : Window
{
    // 歌曲软件自己的设计(与 Windows 版同一套): 暖墨底 + 玫瑰粉/琥珀,
    // 呼应图标三条歌词线中间的粉线, 不照搬音频格式转换的冷蓝紫。
    static readonly Color Bg = Color.Parse("#171310");
    static readonly Color Panel = Color.Parse("#211B17");
    static readonly Color Panel2 = Color.Parse("#2B231D");
    static readonly Color Inset = Color.Parse("#1C1613");
    static readonly Color BorderC = Color.Parse("#3E332B");
    static readonly Color TextC = Color.Parse("#F4EBE3");
    static readonly Color Muted = Color.Parse("#BCA998");
    static readonly Color Accent = Color.Parse("#F2728C");

    static SolidColorBrush Brush(Color c) => new(c);
    static LinearGradientBrush AccentGrad() => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#E85D7A"), 0),
            new GradientStop(Color.Parse("#F2728C"), 0.45),
            new GradientStop(Color.Parse("#E8A15C"), 1),
        }
    };

    string _inputPath;
    bool _running;
    TextBlock _fileName, _fileMeta, _statusText;
    TextBox _artistBox, _titleBox, _albumBox, _lyricsBox, _outBox, _logBox;
    ComboBox _qualityCombo, _fpsCombo;
    Button _mp3Btn, _mp4Btn;
    Border _progressBar, _progressTrack, _dropOverlay, _dropZone;

    string DefaultOutDir
    {
        get
        {
            string music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            if (string.IsNullOrEmpty(music))
                music = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(music, "歌曲MP3-MP4输出");
        }
    }

    public MainWindow()
    {
        Title = "歌曲 MP3 / 同步歌词 MP4";
        Width = 1080; Height = 920; MinWidth = 940; MinHeight = 760;
        Background = Brush(Bg);
        Foreground = Brush(TextC);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        try
        {
            using var s = AssetLoader.Open(new Uri("avares://song-lyric-studio/icon.png"));
            Icon = new WindowIcon(s);
        }
        catch { }
        Content = BuildLayout();
        _outBox.Text = DefaultOutDir;
        Log(Tools.FwReady
            ? "对齐引擎就绪:faster-whisper small(与 Windows 版同引擎)"
            : "警告:faster-whisper 未就绪,纯文本歌词将用均匀分布时间(不准)");
        Log("把音频拖进来,或点「选择音频」开始。");
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            _dropOverlay.IsVisible = true;
            e.DragEffects = DragDropEffects.Copy;
        });
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => _dropOverlay.IsVisible = false);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    // 三条歌词线标记: 中间一条玫瑰粉渐变(与图标同母题)
    static StackPanel LyricLines(double scale = 1)
    {
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 6 * scale };
        sp.Children.Add(new Border
        {
            Width = 34 * scale, Height = 5 * scale, CornerRadius = new CornerRadius(2.5 * scale),
            Background = Brush(Color.Parse("#5A4A3E")), HorizontalAlignment = HorizontalAlignment.Left
        });
        sp.Children.Add(new Border
        {
            Width = 46 * scale, Height = 6 * scale, CornerRadius = new CornerRadius(3 * scale),
            Background = AccentGrad(), HorizontalAlignment = HorizontalAlignment.Left
        });
        sp.Children.Add(new Border
        {
            Width = 28 * scale, Height = 5 * scale, CornerRadius = new CornerRadius(2.5 * scale),
            Background = Brush(Color.Parse("#5A4A3E")), HorizontalAlignment = HorizontalAlignment.Left
        });
        return sp;
    }

    static Border StepBadge(string n) => new()
    {
        Width = 26, Height = 26, CornerRadius = new CornerRadius(13),
        BorderBrush = Brush(Accent), BorderThickness = new Thickness(1.4),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = n, FontSize = 13, FontWeight = FontWeight.Bold,
            Foreground = Brush(Accent),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        }
    };

    static StackPanel StepTitle(string n, string title, string sub = null)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 11 };
        sp.Children.Add(StepBadge(n));
        sp.Children.Add(new TextBlock
        {
            Text = title, FontSize = 15, FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (sub != null)
            sp.Children.Add(new TextBlock
            {
                Text = sub, FontSize = 12, Foreground = Brush(Muted),
                VerticalAlignment = VerticalAlignment.Center
            });
        return sp;
    }

    static Border Card(Control child, Thickness margin = default) => new()
    {
        CornerRadius = new CornerRadius(18), Background = Brush(Panel),
        BorderBrush = Brush(BorderC), BorderThickness = new Thickness(1),
        Padding = new Thickness(18, 16), Margin = margin, Child = child
    };

    // ---------- 布局: 按转化流程纵向排 选歌 -> 信息/歌词 -> 导出 ----------
    Control BuildLayout()
    {
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto"),
            Margin = new Thickness(26, 20, 26, 18)
        };

        // 顶栏
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var titleStack = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 16,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleStack.Children.Add(LyricLines());
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3 };
        titles.Children.Add(new TextBlock
        {
            Text = "歌曲 MP3 / 同步歌词 MP4", FontSize = 21, FontWeight = FontWeight.Bold
        });
        titles.Children.Add(new TextBlock
        {
            Text = "选一首歌,自动找歌词对齐,导出 320k MP3 和竖屏同步歌词 MP4",
            FontSize = 12.5, Foreground = Brush(Muted)
        });
        titleStack.Children.Add(titles);
        header.Children.Add(titleStack);
        var badge = new TextBlock
        {
            Text = "v1.1.13 · Linux", FontSize = 12, Foreground = Brush(Muted),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(badge, 1);
        header.Children.Add(badge);
        root.Children.Add(header);

        // 第一步: 选歌(整宽拖放条)
        _dropZone = new Border
        {
            CornerRadius = new CornerRadius(18),
            BorderBrush = Brush(Color.Parse("#4A3A30")), BorderThickness = new Thickness(1.6),
            Background = Brush(Panel), Padding = new Thickness(18, 15),
            Margin = new Thickness(0, 18, 0, 0)
        };
        Grid.SetRow(_dropZone, 1);
        var dropGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto") };
        dropGrid.Children.Add(StepBadge("1"));
        var noteIcon = new Border
        {
            Width = 58, Height = 58, CornerRadius = new CornerRadius(16),
            Background = AccentGrad(), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 0, 0),
            Child = new TextBlock
            {
                Text = "♪", FontSize = 28, Foreground = Brushes.White,
                FontWeight = FontWeight.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(noteIcon, 1);
        dropGrid.Children.Add(noteIcon);
        var fileTexts = new StackPanel
        {
            Margin = new Thickness(16, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center, Spacing = 4
        };
        _fileName = new TextBlock
        {
            Text = "把音频文件拖到这里", FontSize = 16, FontWeight = FontWeight.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _fileMeta = new TextBlock
        {
            Text = "MP3 · M4A · FLAC · WAV · AAC 等,自动识别歌手歌名和内嵌歌词",
            FontSize = 12.5, Foreground = Brush(Muted),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        fileTexts.Children.Add(_fileName);
        fileTexts.Children.Add(_fileMeta);
        Grid.SetColumn(fileTexts, 2);
        dropGrid.Children.Add(fileTexts);
        var pickBtn = GhostButton("选择音频");
        pickBtn.VerticalAlignment = VerticalAlignment.Center;
        pickBtn.Click += async (_, _) => await PickAudio();
        Grid.SetColumn(pickBtn, 3);
        dropGrid.Children.Add(pickBtn);
        _dropZone.Child = dropGrid;
        root.Children.Add(_dropZone);

        // 第二步: 左歌曲信息, 右歌词
        var middle = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("308,*"),
            Margin = new Thickness(0, 14, 0, 0)
        };
        Grid.SetRow(middle, 2);
        middle.Children.Add(Card(BuildInfoPanel(), new Thickness(0, 0, 14, 0)));
        var lyricsCard = Card(BuildLyricsPanel());
        Grid.SetColumn(lyricsCard, 1);
        middle.Children.Add(lyricsCard);
        root.Children.Add(middle);

        // 第三步: 导出
        var exportCard = Card(BuildExportPanel(), new Thickness(0, 14, 0, 0));
        Grid.SetRow(exportCard, 3);
        root.Children.Add(exportCard);

        // 进度 + 日志
        var bottom = new StackPanel { Margin = new Thickness(0, 14, 0, 0), Spacing = 10 };
        Grid.SetRow(bottom, 4);
        var progGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _progressTrack = new Border
        {
            Height = 8, CornerRadius = new CornerRadius(4),
            Background = Brush(Color.Parse("#332922")),
            VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true
        };
        _progressBar = new Border
        {
            CornerRadius = new CornerRadius(4), Background = AccentGrad(),
            HorizontalAlignment = HorizontalAlignment.Left, Width = 0,
            Transitions = new Transitions
            {
                new DoubleTransition { Property = WidthProperty, Duration = TimeSpan.FromMilliseconds(240) }
            }
        };
        _progressTrack.Child = _progressBar;
        progGrid.Children.Add(_progressTrack);
        _statusText = new TextBlock
        {
            Text = "就绪", FontSize = 12.5, Foreground = Brush(Muted),
            Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_statusText, 1);
        progGrid.Children.Add(_statusText);
        bottom.Children.Add(progGrid);

        _logBox = new TextBox
        {
            IsReadOnly = true, Height = 86, FontSize = 12,
            TextWrapping = TextWrapping.Wrap, AcceptsReturn = true,
            Background = Brush(Inset), Foreground = Brush(Color.Parse("#CDBBA9")),
            CornerRadius = new CornerRadius(12), BorderBrush = Brush(BorderC),
            Padding = new Thickness(14, 11),
            VerticalContentAlignment = VerticalAlignment.Top
        };
        bottom.Children.Add(_logBox);
        root.Children.Add(bottom);

        var overlayHost = new Grid();
        overlayHost.Children.Add(root);
        _dropOverlay = new Border
        {
            Margin = new Thickness(14), CornerRadius = new CornerRadius(20),
            BorderBrush = Brush(Accent), BorderThickness = new Thickness(2.5),
            Background = Brush(Color.Parse("#2E382420")),
            IsVisible = false, IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = "松开鼠标放入这首歌", FontSize = 24, FontWeight = FontWeight.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        overlayHost.Children.Add(_dropOverlay);
        return overlayHost;
    }

    Control BuildInfoPanel()
    {
        var stack = new StackPanel { Spacing = 0 };
        stack.Children.Add(StepTitle("2", "歌曲信息"));
        stack.Children.Add(new TextBlock
        {
            Text = "自动识别,可以改。名字会写进 MP3 标签和 MP4 画面。",
            FontSize = 12, Foreground = Brush(Muted), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 9, 0, 0)
        });
        _artistBox = DarkTextBox("歌手");
        _titleBox = DarkTextBox("歌名");
        _albumBox = DarkTextBox("专辑(可空)");
        AddLabeled(stack, "歌手", _artistBox, 12);
        AddLabeled(stack, "歌名", _titleBox, 10);
        AddLabeled(stack, "专辑(可空)", _albumBox, 10);

        return stack;
    }

    Control BuildLyricsPanel()
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        var headTexts = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        headTexts.Children.Add(new TextBlock
        {
            Text = "歌词(留空就自动找)", FontSize = 15, FontWeight = FontWeight.Bold
        });
        headTexts.Children.Add(new TextBlock
        {
            Text = "粘贴到下面,或拖入 .txt / .lrc。带时间的直接用,纯文本自动对齐到人声;留空依次用内嵌 → 网易云 → 酷狗 → LRCLIB,并和歌曲内容核对。",
            FontSize = 12, Foreground = Brush(Muted), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 12, 0)
        });
        head.Children.Add(headTexts);
        var lyricFileBtn = GhostButton("选择歌词文件");
        lyricFileBtn.VerticalAlignment = VerticalAlignment.Center;
        lyricFileBtn.Click += async (_, _) => await PickLyrics();
        Grid.SetColumn(lyricFileBtn, 1);
        head.Children.Add(lyricFileBtn);
        var lyricClearBtn = GhostButton("清空");
        lyricClearBtn.Margin = new Thickness(8, 0, 0, 0);
        lyricClearBtn.VerticalAlignment = VerticalAlignment.Center;
        lyricClearBtn.Click += (_, _) => _lyricsBox.Text = "";
        Grid.SetColumn(lyricClearBtn, 2);
        head.Children.Add(lyricClearBtn);
        grid.Children.Add(head);

        _lyricsBox = new TextBox
        {
            MinHeight = 130, FontSize = 13, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Watermark = "粘贴歌词到这里(带时间的 .lrc 直接用;纯文本会自动对齐)。\n留空则自动找歌词,并和歌曲内容核对。",
            Background = Brush(Inset), Foreground = Brush(TextC),
            CornerRadius = new CornerRadius(12), BorderBrush = Brush(BorderC),
            Padding = new Thickness(14, 12), Margin = new Thickness(0, 13, 0, 0),
            VerticalContentAlignment = VerticalAlignment.Top
        };
        Grid.SetRow(_lyricsBox, 1);
        grid.Children.Add(_lyricsBox);
        return grid;
    }

    Control BuildExportPanel()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,272") };

        var left = new StackPanel { Margin = new Thickness(0, 0, 20, 0) };
        left.Children.Add(StepTitle("3", "导出", "MP4 是 1080×1920 竖屏,附带一份修正时间的 .lrc"));

        var comboGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            Margin = new Thickness(0, 14, 0, 0)
        };
        _qualityCombo = DarkCombo();
        _qualityCombo.ItemsSource = new[] { "最高画质(推荐)", "高画质", "均衡", "小文件优先" };
        _qualityCombo.SelectedIndex = 0;
        _fpsCombo = DarkCombo();
        _fpsCombo.ItemsSource = new[] { "60 帧(最顺滑)", "30 帧", "24 帧" };
        _fpsCombo.SelectedIndex = 0;
        AddLabeled(comboGrid, 0, "画质", _qualityCombo, new Thickness(0, 0, 12, 0));
        AddLabeled(comboGrid, 1, "帧率", _fpsCombo, new Thickness(0));
        left.Children.Add(comboGrid);

        var outGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("118,*,Auto"),
            Margin = new Thickness(0, 13, 0, 0)
        };
        outGrid.Children.Add(new TextBlock
        {
            Text = "输出文件夹", FontSize = 12.5, Foreground = Brush(Muted),
            VerticalAlignment = VerticalAlignment.Center
        });
        _outBox = DarkTextBox("输出目录");
        Grid.SetColumn(_outBox, 1);
        outGrid.Children.Add(_outBox);
        var browseBtn = GhostButton("浏览");
        browseBtn.Margin = new Thickness(9, 0, 0, 0);
        browseBtn.Click += async (_, _) => await PickOutDir();
        Grid.SetColumn(browseBtn, 2);
        outGrid.Children.Add(browseBtn);
        left.Children.Add(outGrid);
        grid.Children.Add(left);

        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 11 };
        _mp4Btn = PrimaryButton("导出同步歌词 MP4");
        _mp4Btn.Click += async (_, _) => await RunExport(mp4: true);
        right.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(14),
            BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetY = 6, Blur = 18, Color = Color.Parse("#807A2436")
            }),
            Child = _mp4Btn
        });
        _mp3Btn = GhostButton("只导出 MP3(320k 带封面)");
        _mp3Btn.Height = 46;
        _mp3Btn.FontSize = 14;
        _mp3Btn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _mp3Btn.HorizontalContentAlignment = HorizontalAlignment.Center;
        _mp3Btn.Click += async (_, _) => await RunExport(mp4: false);
        right.Children.Add(_mp3Btn);
        right.Children.Add(new TextBlock
        {
            Text = Tools.FwReady
                ? "对齐用 faster-whisper small;MP4 用 CPU 编码(libx264)。"
                : "对齐引擎未就绪:纯文本歌词只能均匀分布时间。",
            FontSize = 12, Foreground = Brush(Muted), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 1, 2, 0)
        });
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }

    // ---------- 小控件 ----------
    static TextBlock FieldLabel(string text) => new()
    {
        Text = text, FontSize = 12.5, Foreground = Brush(Muted)
    };

    static void AddLabeled(StackPanel stack, string label, Control box, double topMargin)
    {
        var sp = new StackPanel { Spacing = 7, Margin = new Thickness(0, topMargin, 0, 0) };
        sp.Children.Add(FieldLabel(label));
        sp.Children.Add(box);
        stack.Children.Add(sp);
    }

    static void AddLabeled(Grid grid, int col, string label, Control box, Thickness margin)
    {
        var sp = new StackPanel { Spacing = 7, Margin = margin };
        sp.Children.Add(FieldLabel(label));
        sp.Children.Add(box);
        Grid.SetColumn(sp, col);
        grid.Children.Add(sp);
    }

    // 单行输入框: 高44、上下 Padding=0、垂直居中,文字不裁切
    // (旧版高40+上下各8的 Padding 把内容区挤到约22px,字形上下被切)
    static TextBox DarkTextBox(string watermark) => new()
    {
        Watermark = watermark, FontSize = 13.5, Height = 44,
        Background = Brush(Inset), Foreground = Brush(TextC),
        CornerRadius = new CornerRadius(12), BorderBrush = Brush(BorderC),
        Padding = new Thickness(13, 0),
        VerticalContentAlignment = VerticalAlignment.Center
    };

    static ComboBox DarkCombo() => new()
    {
        FontSize = 13.5, Height = 44,
        CornerRadius = new CornerRadius(12), Background = Brush(Inset),
        BorderBrush = Brush(BorderC), HorizontalAlignment = HorizontalAlignment.Stretch,
        Padding = new Thickness(13, 0),
        VerticalContentAlignment = VerticalAlignment.Center
    };

    static Button GhostButton(string text) => new()
    {
        Content = text, FontSize = 13.5, MinHeight = 40,
        Foreground = Brush(TextC), Background = Brush(Panel2),
        BorderBrush = Brush(BorderC), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 8),
        VerticalContentAlignment = VerticalAlignment.Center,
        Cursor = new Cursor(StandardCursorType.Hand)
    };

    static Button PrimaryButton(string text) => new()
    {
        Content = text, Height = 56, FontSize = 16, FontWeight = FontWeight.Bold,
        Foreground = Brushes.White, Background = AccentGrad(),
        CornerRadius = new CornerRadius(14),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        Cursor = new Cursor(StandardCursorType.Hand)
    };

    // ---------- 行为 ----------
    void Log(string s)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _logBox.Text = (_logBox.Text ?? "") + s + "\n";
            _logBox.CaretIndex = _logBox.Text.Length;
        });
    }

    void SetProgress(string stage, double p)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _statusText.Text = $"{stage} {p:P0}";
            double w = _progressTrack.Bounds.Width;
            if (w > 0) _progressBar.Width = Math.Clamp(p, 0, 1) * w;
        });
    }

    async Task PickAudio()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择音频文件",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("音频")
                {
                    Patterns = new[] { "*.mp3", "*.m4a", "*.flac", "*.wav", "*.aac", "*.ogg", "*.opus", "*.wma", "*.aiff", "*.alac" }
                },
                FilePickerFileTypes.All
            }
        });
        if (files.Count > 0) SetInput(files[0].Path.LocalPath);
    }

    async Task PickLyrics()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择歌词文件",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("歌词") { Patterns = new[] { "*.lrc", "*.txt" } },
                FilePickerFileTypes.All
            }
        });
        if (files.Count == 0) return;
        try
        {
            _lyricsBox.Text = await File.ReadAllTextAsync(files[0].Path.LocalPath);
            Log("已载入歌词文件:" + Path.GetFileName(files[0].Path.LocalPath));
        }
        catch (Exception ex) { Log("读歌词文件失败:" + ex.Message); }
    }

    async Task PickOutDir()
    {
        var dirs = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择输出文件夹",
            AllowMultiple = false
        });
        if (dirs.Count > 0) _outBox.Text = dirs[0].Path.LocalPath;
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        _dropOverlay.IsVisible = false;
        var files = e.Data.GetFiles();
        if (files == null) return;
        foreach (var f in files)
        {
            string p = f.Path.LocalPath;
            string ext = Path.GetExtension(p).ToLowerInvariant();
            if (ext is ".lrc" or ".txt")
            {
                try { _lyricsBox.Text = File.ReadAllText(p); Log("已载入歌词:" + Path.GetFileName(p)); }
                catch (Exception ex) { Log("读歌词失败:" + ex.Message); }
            }
            else if (File.Exists(p))
            {
                SetInput(p);
                break;
            }
        }
    }

    void SetInput(string path)
    {
        _inputPath = path;
        _fileName.Text = Path.GetFileName(path);
        _fileMeta.Text = "识别中…";
        Task.Run(() =>
        {
            try
            {
                var info = Lyrics.Probe(path);
                Dispatcher.UIThread.Post(() =>
                {
                    _artistBox.Text = T2S.Convert(info.Artist);
                    _titleBox.Text = T2S.Convert(info.Title);
                    _albumBox.Text = T2S.Convert(info.Album);
                    _fileMeta.Text =
                        $"{info.Duration / 60:F0}:{info.Duration % 60:00} · {info.AudioCodec}" +
                        (info.HasCover ? " · 有封面" : " · 无封面(自动匹配)") +
                        (string.IsNullOrWhiteSpace(info.EmbeddedLyrics) ? "" : " · 有内嵌歌词");
                    if (!string.IsNullOrWhiteSpace(info.EmbeddedLyrics) &&
                        string.IsNullOrWhiteSpace(_lyricsBox.Text))
                        _lyricsBox.Text = info.EmbeddedLyrics;
                });
                Log($"已识别:{T2S.Convert(info.Artist)}《{T2S.Convert(info.Title)}》{info.Duration:F0}s");
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() => _fileMeta.Text = "识别失败:" + ex.Message);
                Log("识别失败:" + ex.Message);
            }
        });
    }

    async Task RunExport(bool mp4)
    {
        if (_running) return;
        if (string.IsNullOrEmpty(_inputPath) || !File.Exists(_inputPath))
        {
            Log("先选择一个音频文件。");
            return;
        }
        _running = true;
        _mp3Btn.IsEnabled = _mp4Btn.IsEnabled = false;
        string lyricsText = _lyricsBox.Text?.Trim();
        string lyricsFile = null;
        if (!string.IsNullOrWhiteSpace(lyricsText))
        {
            lyricsFile = Path.Combine(Path.GetTempPath(),
                "song-lyrics-" + Guid.NewGuid().ToString("N")[..8] + ".lrc");
            await File.WriteAllTextAsync(lyricsFile, lyricsText);
        }
        var opt = new JobOptions
        {
            Input = _inputPath,
            Artist = NullIfEmpty(_artistBox.Text),
            Title = NullIfEmpty(_titleBox.Text),
            Album = NullIfEmpty(_albumBox.Text),
            OutDir = NullIfEmpty(_outBox.Text) ?? DefaultOutDir,
            LyricsFile = lyricsFile,
            ExportMp3 = !mp4,
            ExportMp4 = mp4,
            Quality = new[] { 16, 20, 24, 28 }[Math.Max(0, _qualityCombo.SelectedIndex)],
            Fps = new[] { 60, 30, 24 }[Math.Max(0, _fpsCombo.SelectedIndex)],
        };
        try
        {
            var outputs = await Task.Run(() => Pipeline.Run(opt, Log, SetProgress));
            foreach (var o in outputs) Log("输出:" + o);
            SetProgress("完成", 1);
        }
        catch (Exception ex)
        {
            Log("失败:" + ex.Message);
            SetProgress("失败", 0);
        }
        finally
        {
            _running = false;
            _mp3Btn.IsEnabled = _mp4Btn.IsEnabled = true;
            if (lyricsFile != null) try { File.Delete(lyricsFile); } catch { }
        }
    }

    static string NullIfEmpty(string s) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
