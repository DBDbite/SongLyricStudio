using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Wpf;

namespace SongApp;

/// <summary>
/// 播放页: 拖入 mp3/mp4 等歌曲文件, 自动生成可定位歌词。
/// 电脑端按窗口比例自适应排版, 不复用手机竖屏 MP4 的 1080x1920 画布:
/// 宽/中等窗口 = 左封面/歌名 + 右歌词; 窄窗口 = 封面歌名横排在上 + 歌词在下。
/// 播放列表不常驻占位, 做成按钮, 点了从右侧弹出层。封面模糊背景铺满
/// 整个播放区, 歌词字号/行距随窗口高度缩放, 整行高亮、0.45s 过渡起句时启动、零提前、只变亮度,
/// 点歌词行跳到那句。MP4 导出仍是竖屏版式 (Renderer), 与播放页无关。
/// 对齐结果缓存到软件目录单独的「歌词缓存」文件夹 (与输出 MP3/MP4 分开),
/// 同一首歌秒开。同步完成前不播放, 就绪后自动开始。
/// </summary>
public class PlayerPage : UserControl
{
    readonly MediaPlayer _player = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly Button _playBtn = new() { Content = "▶ 播放", Padding = new Thickness(18, 7, 18, 7) };
    readonly Slider _seek = new() { Minimum = 0, Maximum = 1 };
    readonly TextBlock _timeLabel = new() { Text = "0:00 / 0:00", VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _status = new() { Text = "把 mp3 / mp4 等歌曲文件拖进来，自动生成可定位歌词", TextWrapping = TextWrapping.Wrap };
    readonly ListBox _playlist = new();
    readonly TextBlock _placeholder = new()
    {
        Text = "♪\n\n把歌曲拖进来\n自动生成可定位歌词，点歌词行跳转",
        TextAlignment = TextAlignment.Center,
        FontSize = 16, LineHeight = 26,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    // 自适应舞台: 模糊背景铺满 + 内容网格按窗口宽度切换三档布局
    readonly Grid _mainGrid = new();
    readonly Grid _contentGrid = new();
    // 背景图在切歌时预模糊成小图 (见 MakeBlurredBackground), 播放时只是静态图,
    // 不能挂实时 BlurEffect: 全窗口大半径模糊会让每帧歌词刷新都重算, 非常卡
    readonly Image _bgImage = new()
    {
        Stretch = Stretch.UniformToFill,
        Opacity = 0.6,
    };
    readonly Grid _coverPanel = new();
    readonly Border _coverBorder = new()
    {
        CornerRadius = new CornerRadius(20),
        Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x23, 0x1D)),
        Effect = new DropShadowEffect
        {
            BlurRadius = 34, ShadowDepth = 10, Direction = 270,
            Color = Colors.Black, Opacity = 0.55,
        },
    };
    readonly TextBlock _coverNote = new()
    {
        Text = "♪", FontSize = 54, FontWeight = FontWeights.Bold,
        Foreground = Brushes.White,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };
    readonly StackPanel _infoStack = new();
    readonly TextBlock _titleText = new() { FontSize = 26, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _artistText = new() { FontSize = 16, Margin = new Thickness(0, 7, 0, 0), TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _albumText = new() { FontSize = 13, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
    readonly Border _infoDivider = new() { Width = 48, Height = 3, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0, 14, 0, 0) };
    readonly Grid _lyricPanel = new();
    readonly Canvas _lyricCanvas = new() { ClipToBounds = true, Background = Brushes.Transparent };
    readonly TextBlock _markerText = new()
    {
        FontSize = 13, HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 14, 22, 0),
        Visibility = Visibility.Collapsed,
    };
    readonly Button _playlistBtn = new()
    {
        Content = "☰ 播放列表", Padding = new Thickness(16, 7, 16, 7),
        Margin = new Thickness(8, 0, 0, 0),
    };
    readonly Button _mvBtn = new()
    {
        Content = "🎬 找MV", Padding = new Thickness(16, 7, 16, 7),
        Margin = new Thickness(8, 0, 0, 0),
    };
    readonly Button _loopBtn = new()
    {
        Content = "顺序播放", Padding = new Thickness(16, 7, 16, 7),
        Margin = new Thickness(8, 0, 0, 0),
    };
    readonly Button _deskBtn = new()
    {
        Content = "桌面歌词", Padding = new Thickness(16, 7, 16, 7),
        Margin = new Thickness(8, 0, 0, 0),
    };
    bool _loopOne;
    DesktopLyricWindow _deskWin;
    // MV 覆盖层: 左视频 (WebView2 嵌 B站/YouTube/Apple 播放器) + 右候选列表
    readonly Border _mvBorder = new()
    {
        CornerRadius = new CornerRadius(18), ClipToBounds = true,
        Margin = new Thickness(16), Visibility = Visibility.Collapsed,
    };
    readonly ListBox _mvList = new();
    readonly TextBlock _mvStatus = new() { TextWrapping = TextWrapping.Wrap };
    WebView2 _mvWeb;
    List<MvCandidate> _mvCandidates = new();
    MvCandidate _mvCurrent;
    System.Diagnostics.Process _mvDlProc;
    string _mvDlOut;
    bool _mvDlCancelled;
    readonly Button _mvCancelBtn = new()
    {
        Content = "取消下载", Padding = new Thickness(14, 6, 14, 6),
        Margin = new Thickness(16, 0, 16, 10),
        HorizontalAlignment = HorizontalAlignment.Left,
        Visibility = Visibility.Collapsed,
    };
    readonly ProgressBar _mvProgress = new()
    {
        Minimum = 0, Maximum = 100, Value = 0,
        Visibility = Visibility.Collapsed,
        Margin = new Thickness(16, 0, 16, 10),
    };
    readonly Border _playlistBorder = new()
    {
        CornerRadius = new CornerRadius(18), ClipToBounds = true,
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Stretch,
        Width = 340, Margin = new Thickness(16),
        Visibility = Visibility.Collapsed, Opacity = 0,
        RenderTransform = new TranslateTransform(28, 0),
        Effect = new DropShadowEffect
        {
            BlurRadius = 36, ShadowDepth = 8, Direction = 270,
            Color = Colors.Black, Opacity = 0.6,
        },
    };
    bool _playlistOpen;
    bool _renderQueued;
    // 滚轮浏览歌词: _browseCenter 是用户滚到的行位置, 停滚 2.5 秒后
    // 用 0.45 秒平滑动画跳回当前行
    bool _browseActive, _returning;
    double _browseCenter, _returnFrom;
    DateTime _lastWheelAt, _returnStartAt;
    double _lastRenderT = double.NaN;
    readonly List<TextBlock> _pool = new();
    readonly double[] _poolW = new double[15];
    readonly double[] _poolH = new double[15];
    readonly double[] _poolFit = new double[15];
    int _layoutMode = -1;
    double _lastCurSize;

    LyricData _lyric;
    List<double> _singEnds;
    double _duration;
    List<string> _queue = new();
    int _queueIndex = -1;
    string _currentFile;
    bool _seeking, _playing, _queueFromScan = true;
    // 同步门闩: _ready=false 时播放/拖动/点歌词都不能让歌曲先响;
    // _playGen 让快速切歌时旧任务的状态/结果/报错不再覆盖新歌
    bool _ready;
    int _playGen;

    static FontFamily _serif;
    static FontFamily Serif
    {
        get
        {
            if (_serif != null) return _serif;
            try
            {
                string dir = Path.Combine(AppContext.BaseDirectory, "fonts")
                    + Path.DirectorySeparatorChar;
                foreach (var fam in Fonts.GetFontFamilies(dir))
                    if (fam.Source.Contains("Noto", StringComparison.OrdinalIgnoreCase)
                        || fam.FamilyNames.Values.Any(n =>
                            n.Contains("Noto Serif", StringComparison.OrdinalIgnoreCase)))
                    { _serif = fam; return _serif; }
            }
            catch { }
            _serif = new FontFamily("Microsoft YaHei UI, Microsoft YaHei");
            return _serif;
        }
    }

    public PlayerPage()
    {
        _playBtn.Style = (Style)FindResource("PrimaryButton");
        _status.Foreground = (Brush)FindResource("TextBrush");
        _status.FontSize = 14;
        _status.Margin = new Thickness(2, 0, 0, 8);
        _timeLabel.Foreground = (Brush)FindResource("TextBrush");
        _timeLabel.FontSize = 13;
        _placeholder.Foreground = (Brush)FindResource("MutedBrush");
        _playlist.Background = Brushes.Transparent;
        _playlist.Foreground = (Brush)FindResource("TextBrush");
        _playlist.BorderThickness = new Thickness(0);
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
        // 长文件名省略号截断, 不横向滚动、不溢出列表框
        ScrollViewer.SetHorizontalScrollBarVisibility(_playlist, ScrollBarVisibility.Disabled);
        var itemData = new DataTemplate();
        var txtFactory = new System.Windows.FrameworkElementFactory(typeof(TextBlock));
        txtFactory.SetBinding(TextBlock.TextProperty, new Binding());
        txtFactory.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        itemData.VisualTree = txtFactory;
        _playlist.ItemTemplate = itemData;
        _playlist.ItemContainerStyle = new Style(typeof(ListBoxItem))
        {
            Setters =
            {
                new Setter(ListBoxItem.TemplateProperty, itemTemplate),
                new Setter(ListBoxItem.ForegroundProperty, (Brush)FindResource("TextBrush")),
            },
        };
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
            if (_playlist.SelectedIndex >= 0)
            {
                PlayAt(_playlist.SelectedIndex);
                TogglePlaylist(false);
            }
        };
        _playlistBtn.Style = (Style)FindResource("GhostButton");
        _mvBtn.Style = (Style)FindResource("GhostButton");
        _mvBtn.Click += (_, _) => OpenMv();
        _loopBtn.Style = (Style)FindResource("GhostButton");
        _loopBtn.Click += (_, _) =>
        {
            _loopOne = !_loopOne;
            _loopBtn.Content = _loopOne ? "🔂 单曲循环" : "顺序播放";
            _status.Text = _loopOne ? "已切到单曲循环" : "已切到顺序播放";
        };
        _deskBtn.Style = (Style)FindResource("GhostButton");
        _deskBtn.Click += (_, _) => ToggleDesktopLyrics();
        _playlistBtn.Click += (_, _) => TogglePlaylist();
        _player.MediaEnded += (_, _) =>
        {
            if (_loopOne)
            {
                _player.Position = TimeSpan.Zero;
                _player.Play();
            }
            else PlayAt(_queueIndex + 1);
        };
        _timer.Tick += OnTick;
        CompositionTarget.Rendering += OnRendering;

        var controls = new DockPanel { Margin = new Thickness(0, 8, 0, 4) };
        var btns = new StackPanel { Orientation = Orientation.Horizontal };
        btns.Children.Add(openBtn); btns.Children.Add(prevBtn);
        btns.Children.Add(_playBtn); btns.Children.Add(nextBtn);
        btns.Children.Add(_playlistBtn);
        btns.Children.Add(_mvBtn);
        btns.Children.Add(_loopBtn);
        btns.Children.Add(_deskBtn);
        DockPanel.SetDock(btns, Dock.Left);
        DockPanel.SetDock(_timeLabel, Dock.Right);
        controls.Children.Add(btns);
        controls.Children.Add(_timeLabel);
        controls.Children.Add(_seek);

        // 封面 + 歌名/歌手/专辑
        _titleText.FontFamily = Serif;
        _titleText.Foreground = Brushes.White;
        _artistText.Foreground = new SolidColorBrush(Color.FromRgb(0xEB, 0xEB, 0xEB));
        _albumText.Foreground = new SolidColorBrush(Color.FromRgb(0xBE, 0xBE, 0xBE));
        _infoDivider.Background = (Brush)FindResource("AccentGradient");
        _infoStack.Children.Add(_titleText);
        _infoStack.Children.Add(_artistText);
        _infoStack.Children.Add(_albumText);
        _infoStack.Children.Add(_infoDivider);
        _coverBorder.Child = _coverNote;
        _coverPanel.Children.Add(_coverBorder);
        _coverPanel.Children.Add(_infoStack);

        // 歌词区: 行池复用, 位置/透明度/缩放由 RenderLyrics 按窗口尺寸算
        for (int i = 0; i < _pool.Count + 15 && _pool.Count < 15; i++)
        {
            var tb = new TextBlock
            {
                FontFamily = Serif,
                Foreground = Brushes.White,
                TextAlignment = TextAlignment.Center,
                Cursor = Cursors.Hand,
                Tag = -1,
                Visibility = Visibility.Collapsed,
                RenderTransformOrigin = new Point(0.5, 0.5),
                // 平移+缩放全走 RenderTransform 合成层, 每帧不触发布局重排
                RenderTransform = new TransformGroup
                {
                    Children = { new ScaleTransform(1, 1), new TranslateTransform(0, 0) },
                },
                CacheMode = new BitmapCache(),
            };
            tb.MouseLeftButtonDown += (_, e) =>
            {
                if (tb.Tag is int line && line >= 0) { SeekToLine(line); e.Handled = true; }
            };
            _pool.Add(tb);
            _lyricCanvas.Children.Add(tb);
        }
        _markerText.Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xC8));
        _lyricPanel.Children.Add(_lyricCanvas);
        _lyricPanel.Children.Add(_markerText);
        _lyricCanvas.MouseLeftButtonDown += OnLyricCanvasClick;
        _lyricPanel.MouseWheel += OnLyricWheel;
        _lyricCanvas.SizeChanged += (_, _) => ScheduleRenderLyrics();

        // 播放列表 (带标题, 宽窗口时在右侧整列, 不再在底部留一大片空)
        var playlistGrid = new Grid();
        playlistGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        playlistGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var playlistTitle = new TextBlock
        {
            Text = "播放列表", FontSize = 13, FontWeight = FontWeights.Bold,
            Foreground = (Brush)FindResource("MutedBrush"),
            Margin = new Thickness(16, 12, 16, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var playlistClose = new Button
        {
            Content = "✕", Padding = new Thickness(10, 2, 10, 2),
            Style = (Style)FindResource("GhostButton"),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 10, 0),
        };
        playlistClose.Click += (_, _) => TogglePlaylist(false);
        var playlistHeader = new Grid();
        playlistHeader.Children.Add(playlistTitle);
        playlistHeader.Children.Add(playlistClose);
        Grid.SetRow(playlistHeader, 0);
        Grid.SetRow(_playlist, 1);
        playlistGrid.Children.Add(playlistHeader);
        playlistGrid.Children.Add(_playlist);
        _playlistBorder.Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x21, 0x1B, 0x17));
        _playlistBorder.BorderBrush = (Brush)FindResource("BorderBrush");
        _playlistBorder.BorderThickness = new Thickness(1);
        _playlistBorder.Child = playlistGrid;

        // 舞台: 模糊封面铺满整个播放区 + 压暗层 + 内容
        RenderOptions.SetBitmapScalingMode(_bgImage, BitmapScalingMode.LowQuality);
        _mainGrid.Children.Add(_bgImage);
        _mainGrid.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xB8, 0x17, 0x13, 0x10)),
        });
        _contentGrid.Children.Add(_coverPanel);
        _contentGrid.Children.Add(_lyricPanel);
        _mainGrid.Children.Add(_contentGrid);
        _mainGrid.Children.Add(_placeholder);
        _mainGrid.Children.Add(_playlistBorder);
        BuildMvOverlay();
        _mainGrid.Children.Add(_mvBorder);
        _coverPanel.Visibility = Visibility.Collapsed;
        _lyricPanel.Visibility = Visibility.Collapsed;
        _mainGrid.SizeChanged += (_, e) => ApplyLayout(e.NewSize.Width, e.NewSize.Height);

        var root = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(_status, Dock.Top);
        DockPanel.SetDock(controls, Dock.Bottom);
        root.Children.Add(_status);
        root.Children.Add(controls);
        root.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(18),
            ClipToBounds = true,
            Background = (Brush)FindResource("PanelBrush"),
            BorderBrush = (Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            Child = _mainGrid,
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

    /// <summary>
    /// 按播放区实际宽高切换布局。宽 (&gt;=1240) / 中 (&gt;=820): 封面 | 歌词;
    /// 窄: 封面歌名横排 + 歌词。播放列表是弹出层, 不参与布局。
    /// 封面边长随窗口高度缩放, 歌词字号/行距在 RenderLyrics 里随高度缩放。
    /// </summary>
    void ApplyLayout(double w, double h)
    {
        if (w <= 0 || h <= 0) return;
        int mode = w >= 1240 ? 2 : w >= 820 ? 1 : 0;
        if (mode != _layoutMode)
        {
            _layoutMode = mode;
            _contentGrid.ColumnDefinitions.Clear();
            _contentGrid.RowDefinitions.Clear();
            _coverPanel.ColumnDefinitions.Clear();
            _coverPanel.RowDefinitions.Clear();
            if (mode == 2)
            {
                _contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(360) });
                _contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                _contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                Place(_coverPanel, 0, 0, 1, 1, new Thickness(28, 24, 4, 24));
                Place(_lyricPanel, 1, 0, 1, 1, new Thickness(4, 10, 16, 10));
                CoverVertical();
            }
            else if (mode == 1)
            {
                _contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(310) });
                _contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                _contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                Place(_coverPanel, 0, 0, 1, 1, new Thickness(24, 20, 4, 20));
                Place(_lyricPanel, 1, 0, 1, 1, new Thickness(4, 8, 12, 8));
                CoverVertical();
            }
            else
            {
                _contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                _contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                _contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                Place(_coverPanel, 0, 0, 1, 1, new Thickness(20, 16, 20, 4));
                Place(_lyricPanel, 0, 1, 1, 1, new Thickness(8, 4, 8, 4));
                // 窄窗口: 封面小图 + 歌名横排
                _coverPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                _coverPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                _coverPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(_coverBorder, 0); Grid.SetRow(_coverBorder, 0);
                Grid.SetColumn(_infoStack, 1); Grid.SetRow(_infoStack, 0);
                _coverBorder.HorizontalAlignment = HorizontalAlignment.Left;
                _coverBorder.VerticalAlignment = VerticalAlignment.Center;
                _infoStack.Margin = new Thickness(18, 0, 0, 0);
                _infoStack.VerticalAlignment = VerticalAlignment.Center;
                _titleText.TextAlignment = TextAlignment.Left;
                _artistText.TextAlignment = TextAlignment.Left;
                _albumText.TextAlignment = TextAlignment.Left;
                _infoDivider.HorizontalAlignment = HorizontalAlignment.Left;
            }
        }
        // 封面边长随窗口走, 不固定死
        double cover = mode switch
        {
            2 => M.Clamp(Math.Min(300, h * 0.52), 190, 300),
            1 => M.Clamp(Math.Min(262, h * 0.55), 170, 262),
            _ => 104,
        };
        _coverBorder.Width = cover;
        _coverBorder.Height = cover;
        _playlistBorder.Width = M.Clamp(w * 0.32, 280, 360);
        ScheduleRenderLyrics();
    }

    /// <summary>播放列表弹出层: 点按钮从右侧滑出, 再点/点✕/双击选歌收起。</summary>
    void BuildMvOverlay()
    {
        _mvBorder.Background = new SolidColorBrush(Color.FromArgb(0xF5, 0x17, 0x13, 0x10));
        _mvBorder.BorderBrush = (Brush)FindResource("BorderBrush");
        _mvBorder.BorderThickness = new Thickness(1);
        _mvStatus.Foreground = (Brush)FindResource("TextBrush");
        _mvStatus.FontSize = 14;
        _mvList.Background = Brushes.Transparent;
        _mvList.Foreground = (Brush)FindResource("TextBrush");
        _mvList.BorderThickness = new Thickness(0);
        _mvList.FontSize = 13.5;
        ScrollViewer.SetHorizontalScrollBarVisibility(_mvList, ScrollBarVisibility.Disabled);
        _mvList.SelectionChanged += (_, _) =>
        {
            if (_mvList.SelectedIndex >= 0 &&
                _mvList.SelectedIndex < _mvCandidates.Count)
                PlayMv(_mvCandidates[_mvList.SelectedIndex]);
        };

        var header = new DockPanel { Margin = new Thickness(16, 12, 16, 8) };
        var close = new Button
        {
            Content = "✕ 关闭MV", Padding = new Thickness(14, 6, 14, 6),
            Style = (Style)FindResource("GhostButton"),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        close.Click += (_, _) => CloseMv();
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        var dl = new Button
        {
            Content = "下载MV", Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0),
            Style = (Style)FindResource("GhostButton"),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        dl.Click += (_, _) => DownloadMv();
        DockPanel.SetDock(dl, Dock.Right);
        header.Children.Add(dl);
        header.Children.Add(_mvStatus);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition
            { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(330) });
        _mvWeb = new WebView2 { Margin = new Thickness(16, 0, 8, 16) };
        Grid.SetColumn(_mvWeb, 0);
        Grid.SetColumn(_mvList, 1);
        _mvList.Margin = new Thickness(8, 0, 16, 16);
        body.Children.Add(_mvWeb);
        body.Children.Add(_mvList);

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition
            { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(header, 0);
        Grid.SetRow(_mvProgress, 1);
        Grid.SetRow(body, 2);
        grid.Children.Add(header);
        grid.Children.Add(_mvProgress);
        grid.Children.Add(body);
        _mvBorder.Child = grid;
    }

    async void OpenMv()
    {
        string artist = _artistText.Text?.Trim();
        string title = _titleText.Text?.Trim();
        if (string.IsNullOrEmpty(title))
        {
            _status.Text = "先打开一首歌，再找它的原唱 MV";
            return;
        }
        if (_playing) TogglePlay(); // MV 出声, 本地先暂停
        _mvBorder.Visibility = Visibility.Visible;
        _mvStatus.Text = $"正在找 {artist}《{title}》的原唱 MV…";
        _mvList.Items.Clear();
        var list = await Task.Run(() =>
            MvSearch.Search(artist, title, _duration, null));
        _mvCandidates = list;
        if (list.Count == 0)
        {
            _mvStatus.Text = $"没找到 {artist}《{title}》的 MV（官方和 B站/YouTube 都没有合适的）";
            return;
        }
        foreach (var c in list)
        {
            var row = new DockPanel();
            var dlBtn = new Button
            {
                Content = "下载", Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)FindResource("GhostButton"),
                ToolTip = new TextBlock
                {
                    Text = "下载这个 MV",
                    Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xE8, 0xDC)),
                },
            };
            var cand = c;
            dlBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _mvCurrent = cand;
                DownloadMv();
            };
            DockPanel.SetDock(dlBtn, Dock.Right);
            row.Children.Add(dlBtn);
            row.Children.Add(new TextBlock
            {
                Text = $"[{c.Source}] {c.Title}\n{c.Uploader}" +
                    (c.DurationSec > 0
                        ? $" · {(int)c.DurationSec / 60}:{(int)c.DurationSec % 60:D2}" : ""),
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)FindResource("TextBrush"),
            });
            _mvList.Items.Add(row);
        }
        _mvStatus.Text = list.Any(c => c.Official)
            ? $"有官方 MV（Apple 需登录播不动），先播能直接看的原唱版，共 {list.Count} 个候选右侧可换"
            : $"没找到官方 MV，下面是 B站/YouTube 候选（已过滤翻唱优先原唱），正在播第一个";
        _mvList.SelectedIndex = 0;
    }

    async void PlayMv(MvCandidate c)
    {
        _mvCurrent = c;
        try
        {
            await _mvWeb.EnsureCoreWebView2Async();
            // 不能直接 Navigate 嵌入地址: 无来源页 YouTube 报错误 153。
            // 生成本地播放页经虚拟域名加载, iframe 带正常 referer。
            string dir = Path.Combine(Path.GetTempPath(), "SongLyricStudio-mv");
            Directory.CreateDirectory(dir);
            string src = c.EmbedUrl.Replace("&", "&amp;");
            bool direct = c.EmbedUrl.Contains(".mp4");
            string player = direct
                ? $"<video src=\"{src}\" autoplay controls " +
                  "style=\"width:100%;height:100%;background:#000\"></video>"
                : $"<iframe src=\"{src}\" referrerpolicy=\"origin\" " +
                  "allow=\"autoplay; encrypted-media; fullscreen\" allowfullscreen></iframe>";
            File.WriteAllText(Path.Combine(dir, "player.html"),
                "<!doctype html><html><head><meta charset=utf-8>" +
                "<meta name=referrer content=origin>" +
                "<style>html,body{margin:0;height:100%;background:#000}" +
                "iframe{width:100%;height:100%;border:0}</style></head><body>" +
                player + "</body></html>");
            _mvWeb.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "mv.songlyricstudio.local", dir,
                Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.Allow);
            _mvWeb.CoreWebView2.Navigate(
                "https://mv.songlyricstudio.local/player.html?t=" +
                DateTime.Now.Ticks);
        }
        catch (Exception ex)
        {
            _mvStatus.Text = "软件内播放器起不来（可能缺 WebView2 运行时），" +
                "已用浏览器打开：" + ex.Message;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    { FileName = c.PageUrl, UseShellExecute = true });
            }
            catch { }
        }
    }

    static string Q(string a) =>
        a.IndexOfAny(new[] { ' ', '"' }) >= 0
            ? "\"" + a.Replace("\"", "\\\"") + "\"" : a;

    async void DownloadMv()
    {
        var c = _mvCurrent;
        if (c == null) { _mvStatus.Text = "先选一个 MV 再下载"; return; }
        if (c.Source.Contains("Apple"))
        {
            _mvStatus.Text = "Apple 官方 MV 有版权保护下不了，换 B站/YouTube/网易云的下";
            return;
        }
        string safe = string.Join("_", (c.Title ?? "MV").Split(
            Path.GetInvalidFileNameChars()));
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = safe + ".mp4",
            Filter = "MP4 视频|*.mp4",
            InitialDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads"),
        };
        if (dlg.ShowDialog() != true) return;
        string outFile = dlg.FileName;
        string tools = Path.Combine(AppContext.BaseDirectory, "tools");
        bool direct = c.EmbedUrl.Contains(".mp4");
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        if (direct)
        {
            psi.FileName = Path.Combine(tools, "curl", "curl.exe");
            psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q("--cacert");
            psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q(Path.Combine(tools, "curl", "curl-ca-bundle.crt"));
            psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q("-L");
            psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q("-o"); psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q(outFile);
            psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q(c.EmbedUrl);
        }
        else
        {
            psi.FileName = Path.Combine(tools, "ytdlp", "yt-dlp.exe");
            psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q("-f"); psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q("bv*[height<=1080]+ba/b[height<=1080]/b");
            psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q("--merge-output-format"); psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q("mp4");
            psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q("--ffmpeg-location");
            psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q(Path.Combine(tools, "ffmpeg"));
            psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q("--no-playlist");
            psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q("-N"); psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q("8");
            psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q("-o"); psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q(outFile);
            psi.Arguments += (psi.Arguments.Length > 0 ? " " : "") + Q(c.PageUrl);
        }
        _mvStatus.Text = $"正在下载 MV… {c.Title}";
        _mvProgress.Value = 0;
        _mvProgress.Visibility = Visibility.Visible;
        _mvCancelBtn.Visibility = Visibility.Visible;
        _mvDlOut = outFile;
        _mvDlCancelled = false;
        try
        {
            using var proc = System.Diagnostics.Process.Start(psi);
            _mvDlProc = proc;
            var errTask = proc.StandardError.ReadToEndAsync();
            string line;
            while ((line = await proc.StandardOutput.ReadLineAsync()) != null)
            {
                var m = System.Text.RegularExpressions.Regex.Match(
                    line, @"(\d+\.\d+)%");
                if (m.Success)
                {
                    _mvStatus.Text = $"正在下载 MV… {m.Groups[1].Value}%";
                    if (double.TryParse(m.Groups[1].Value, out double pct))
                        _mvProgress.Value = pct;
                }
            }
            await Task.Run(() => proc.WaitForExit());
            string err = await errTask;
            _mvProgress.Visibility = Visibility.Collapsed;
            _mvCancelBtn.Visibility = Visibility.Collapsed;
            _mvDlProc = null;
            if (_mvDlCancelled)
            {
                CleanupMvDownloadFiles();
                _mvStatus.Text = "下载已取消，已下的东西删干净了";
            }
            else if (proc.ExitCode == 0 && File.Exists(outFile))
                _mvStatus.Text = "MV 下载好了：" + outFile;
            else
                _mvStatus.Text = "MV 下载失败：" +
                    (err.Length > 200 ? err[^200..] : err);
        }
        catch (Exception ex)
        {
            _mvProgress.Visibility = Visibility.Collapsed;
            _mvCancelBtn.Visibility = Visibility.Collapsed;
            _mvDlProc = null;
            if (_mvDlCancelled)
            {
                CleanupMvDownloadFiles();
                _mvStatus.Text = "下载已取消，已下的东西删干净了";
            }
            else _mvStatus.Text = "MV 下载失败：" + ex.Message;
        }
    }

    static void KillTree(System.Diagnostics.Process proc)
    {
        if (proc == null) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "taskkill",
                Arguments = $"/PID {proc.Id} /T /F",
                UseShellExecute = false, CreateNoWindow = true,
            })?.WaitForExit(3000);
        }
        catch { try { proc.Kill(); } catch { } }
    }

    void CancelMvDownload(bool silent = false)
    {
        if (_mvDlProc == null) return;
        _mvDlCancelled = true;
        KillTree(_mvDlProc);
        if (!silent) _mvStatus.Text = "正在取消下载…";
    }

    void CleanupMvDownloadFiles()
    {
        if (string.IsNullOrEmpty(_mvDlOut)) return;
        try
        {
            string dir = Path.GetDirectoryName(_mvDlOut);
            string name = Path.GetFileName(_mvDlOut);
            foreach (string f in Directory.GetFiles(dir, name + "*"))
                try { File.Delete(f); } catch { }
            foreach (string f in Directory.GetFiles(dir,
                         Path.GetFileNameWithoutExtension(name) + "*.part*"))
                try { File.Delete(f); } catch { }
        }
        catch { }
    }

    void CloseMv()
    {
        _mvBorder.Visibility = Visibility.Collapsed;
        try { _mvWeb.CoreWebView2?.Navigate("about:blank"); } catch { }
    }

    void TogglePlaylist(bool? open = null)
    {
        _playlistOpen = open ?? !_playlistOpen;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(180);
        if (_playlistOpen)
        {
            _playlistBorder.Visibility = Visibility.Visible;
            _playlistBorder.BeginAnimation(OpacityProperty,
                new DoubleAnimation(1, dur) { EasingFunction = ease });
            ((TranslateTransform)_playlistBorder.RenderTransform).BeginAnimation(
                TranslateTransform.XProperty,
                new DoubleAnimation(0, dur) { EasingFunction = ease });
        }
        else
        {
            var fade = new DoubleAnimation(0, dur) { EasingFunction = ease };
            fade.Completed += (_, _) =>
            { if (!_playlistOpen) _playlistBorder.Visibility = Visibility.Collapsed; };
            _playlistBorder.BeginAnimation(OpacityProperty, fade);
            ((TranslateTransform)_playlistBorder.RenderTransform).BeginAnimation(
                TranslateTransform.XProperty,
                new DoubleAnimation(28, dur) { EasingFunction = ease });
        }
    }

    void CoverVertical()
    {
        _coverPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _coverPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _coverPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_coverBorder, 0); Grid.SetRow(_coverBorder, 0);
        Grid.SetColumn(_infoStack, 0); Grid.SetRow(_infoStack, 1);
        _coverBorder.HorizontalAlignment = HorizontalAlignment.Center;
        _coverBorder.VerticalAlignment = VerticalAlignment.Top;
        _coverPanel.VerticalAlignment = VerticalAlignment.Center;
        _infoStack.Margin = new Thickness(6, 20, 6, 0);
        _infoStack.VerticalAlignment = VerticalAlignment.Top;
        _titleText.TextAlignment = TextAlignment.Center;
        _artistText.TextAlignment = TextAlignment.Center;
        _albumText.TextAlignment = TextAlignment.Center;
        _infoDivider.HorizontalAlignment = HorizontalAlignment.Center;
    }

    static void Place(UIElement el, int col, int row, int colSpan, int rowSpan, Thickness margin)
    {
        Grid.SetColumn(el, col);
        Grid.SetRow(el, row);
        Grid.SetColumnSpan(el, colSpan);
        Grid.SetRowSpan(el, rowSpan);
        if (el is FrameworkElement fe) fe.Margin = margin;
    }

    void SetSongVisual(string coverPath, string title, string artist, string album)
    {
        try
        {
            var cover = LoadBitmap(coverPath, 900);
            _coverBorder.Background = new ImageBrush(cover) { Stretch = Stretch.UniformToFill };
            _coverNote.Visibility = Visibility.Collapsed;
            _bgImage.Source = MakeBlurredBackground(coverPath);
        }
        catch
        {
            _coverBorder.Background = (Brush)FindResource("AccentGradient");
            _coverNote.Visibility = Visibility.Visible;
            _bgImage.Source = null;
        }
        _titleText.Text = title;
        _artistText.Text = artist;
        _albumText.Text = album ?? "";
        _albumText.Visibility = string.IsNullOrWhiteSpace(album)
            ? Visibility.Collapsed : Visibility.Visible;
        _coverPanel.Visibility = Visibility.Visible;
        _lyricPanel.Visibility = Visibility.Visible;
        _placeholder.Visibility = Visibility.Collapsed;
        foreach (var tb in _pool) tb.Tag = -1;
        _lastCurSize = 0;
        ScheduleRenderLyrics();
    }

    void ClearSongVisual()
    {
        _browseActive = false;
        _returning = false;
        _lyric = null;
        _singEnds = null;
        _bgImage.Source = null;
        _coverPanel.Visibility = Visibility.Collapsed;
        _lyricPanel.Visibility = Visibility.Collapsed;
        _markerText.Visibility = Visibility.Collapsed;
        foreach (var tb in _pool) { tb.Tag = -1; tb.Visibility = Visibility.Collapsed; }
    }

    /// <summary>
    /// 切歌时一次性把封面模糊成 480x320 小图当背景, 之后每帧只是贴静态图。
    /// 实时 BlurEffect 挂全窗口图上是卡顿主因, 不能用。
    /// </summary>
    static ImageSource MakeBlurredBackground(string coverPath)
    {
        var cover = LoadBitmap(coverPath, 360);
        const int bw = 480, bh = 320;
        double scale = Math.Max((double)bw / cover.PixelWidth,
                                (double)bh / cover.PixelHeight) * 1.25;
        double dw = cover.PixelWidth * scale, dh = cover.PixelHeight * scale;
        var visual = new DrawingVisual { Effect = new BlurEffect { Radius = 30 } };
        using (var dc = visual.RenderOpen())
            dc.DrawImage(cover, new Rect((bw - dw) / 2, (bh - dh) / 2, dw, dh));
        var rtb = new RenderTargetBitmap(bw, bh, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    static BitmapImage LoadBitmap(string path, int decodeWidth)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.UriSource = new Uri(Path.GetFullPath(path), UriKind.Absolute);
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = decodeWidth;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    // ---------- 歌词排版 (整行高亮, 0.45s 过渡起句时启动、零提前, 与 MP4 同节奏) ----------
    const double Trans = 0.45, Lead = 0.0;
    static double LyricSpacing(double canvasH) => M.Clamp(canvasH / 11.0, 44, 76);
        // 梯形速度曲线: 峰值速度1.22/T（smoothstep为1.5/T），换行帧间变化更小
    static double Ease(double p)
    {
        const double a = 0.18, vmax = 1.0 / (1.0 - a);
        if (p < a) return vmax * p * p / (2 * a);
        if (p > 1 - a) return 1.0 - vmax * (1 - p) * (1 - p) / (2 * a);
        return vmax * (p - a / 2);
    }

    (double offset, Dictionary<int, double> hl, string marker, double markerAlpha) LyricStateAt(double t)
    {
        int n = _lyric.Lines.Count;
        int i = _lyric.Times.BinarySearch(t);
        i = i >= 0 ? i : ~i - 1;
        // 行切换过渡起句时才启动、共0.45s，零提前；
        // 前奏/间奏标记从起句开始0.30s淡出
        double MarkerAlpha(int idx) =>
            M.Clamp(1.0 - (t - _lyric.Times[idx]) / 0.30, 0, 1);
        (double, Dictionary<int, double>, string, double) Transition(int idx)
        {
            double p = Ease((t - (_lyric.Times[idx] - Lead)) / Trans);
            if (idx == 0) return (0, new() { [0] = p }, "前奏", MarkerAlpha(0));
            double offset = (idx - 1) + p;
            if (_lyric.Times[idx] - _singEnds[idx - 1] > 4.0)
                return (offset, new() { [idx] = p }, "间奏", MarkerAlpha(idx));
            return (offset, new() { [idx - 1] = 1 - p, [idx] = p }, null, 0);
        }
        if (i >= 0 && t < _lyric.Times[i] - Lead + Trans) return Transition(i);
        if (i + 1 < n && t >= _lyric.Times[i + 1] - Lead) return Transition(i + 1);
        if (i < 0) return (0, new(), "前奏", 1.0);
        double next = i + 1 < n ? _lyric.Times[i + 1] : _duration;
        bool longGap = next - _singEnds[i] > 4.0;
        if (t <= _singEnds[i] || !longGap)
            return (i, new() { [i] = 1.0 }, null, 0);
        string mk = i + 1 < n ? "间奏" : "尾奏";
        if (t < _singEnds[i] + Trans)
        {
            double p = Ease((t - _singEnds[i]) / Trans);
            return (i, new() { [i] = 1 - p }, mk, p);
        }
        return (i, new(), mk, 1.0);
    }

    void ScheduleRenderLyrics()
    {
        if (_renderQueued) return;
        _renderQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _renderQueued = false;
            RenderLyrics(_player.Position.TotalSeconds, force: true);
        });
    }

    void RenderLyrics(double t, bool force = false)
    {
        // 暂停/静止时时间不变就不重绘 (浏览/跳回动画期间除外)
        if (!force && !_browseActive && Math.Abs(t - _lastRenderT) < 0.001) return;
        _lastRenderT = t;
        double cw = _lyricCanvas.ActualWidth, ch = _lyricCanvas.ActualHeight;
        if (_lyric == null || _singEnds == null || cw <= 0 || ch <= 0) return;
        var (curOffset, hl, marker, ma) = LyricStateAt(t);
        double offset = DisplayOffset(curOffset);
        double spacing = LyricSpacing(ch);
        double curSize = M.Clamp(spacing * 0.34, 18, 26);
        if (Math.Abs(curSize - _lastCurSize) > 0.5)
        {
            _lastCurSize = curSize;
            foreach (var tb in _pool) tb.Tag = -1;
        }
        double maxW = Math.Max(120, cw - 56);
        int radius = Math.Min(7, (int)Math.Ceiling(ch / 2 / spacing));
        int lo = Math.Max(0, (int)Math.Floor(offset) - radius);
        int hi = Math.Min(_lyric.Lines.Count - 1, (int)Math.Ceiling(offset) + radius);
        int slot = 0;
        for (int i = lo; i <= hi && slot < _pool.Count; i++, slot++)
        {
            var tb = _pool[slot];
            if (tb.Tag is not int tag || tag != i)
            {
                tb.Tag = i;
                tb.Text = _lyric.Lines[i];
                tb.FontSize = curSize;
                tb.FontWeight = FontWeights.Bold;
                // 必须先设为可见再量宽: Collapsed 元素 Measure 结果是 0,
                // 拿 0 宽算居中会把行左边缘放到画布中心, 整行右偏被裁
                // (首次打开全行如此, 改窗口大小后重测才恢复)
                tb.Visibility = Visibility.Visible;
                tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                _poolW[slot] = tb.DesiredSize.Width;
                _poolH[slot] = tb.DesiredSize.Height;
                if (_poolW[slot] <= 0) tb.Tag = -1; // 量到 0 不缓存, 下一帧重测
                _poolFit[slot] = Math.Min(1.0, maxW / Math.Max(1, _poolW[slot]));
            }
            double dist = Math.Abs(i - offset);
            double y = ch / 2 + (i - offset) * spacing;
            double wgt = hl.TryGetValue(i, out var w) ? w : 0;
            double dimOpacity = M.Clamp(0.62 - 0.11 * dist, 0.14, 0.62);
            double edge = M.Clamp((ch / 2 + spacing * 0.4 - Math.Abs(y - ch / 2)) / spacing, 0, 1);
            tb.Opacity = (dimOpacity + (1 - dimOpacity) * wgt) * edge;
            // 当前行与上下行同字号同字重、只变亮度，字形不变才不闪
            if (tb.FontWeight != FontWeights.Bold) tb.FontWeight = FontWeights.Bold;
            double fit = Math.Min(1.0, maxW / Math.Max(1, _poolW[slot]));
            var group = (TransformGroup)tb.RenderTransform;
            var scaleT = (ScaleTransform)group.Children[0];
            var moveT = (TranslateTransform)group.Children[1];
            scaleT.ScaleX = fit;
            scaleT.ScaleY = fit;
            moveT.X = (cw - _poolW[slot]) / 2;
            moveT.Y = y - _poolH[slot] / 2;
            var vis = edge <= 0.02 ? Visibility.Collapsed : Visibility.Visible;
            if (tb.Visibility != vis) tb.Visibility = vis;
        }
        for (; slot < _pool.Count; slot++)
        {
            _pool[slot].Tag = -1;
            _pool[slot].Visibility = Visibility.Collapsed;
        }
        if (marker != null && ma > 0.02)
        {
            _markerText.Text = marker;
            _markerText.Opacity = 0.8 * ma;
            _markerText.Visibility = Visibility.Visible;
        }
        else _markerText.Visibility = Visibility.Collapsed;
    }

    void OnLyricWheel(object sender, MouseWheelEventArgs e)
    {
        if (_lyric == null || !_ready) return;
        if (!_browseActive)
        {
            var (offset, _, _, _) = LyricStateAt(_player.Position.TotalSeconds);
            _browseCenter = offset;
            _browseActive = true;
        }
        _returning = false;
        // 滚轮向下看后面的歌词, 一格约 2.5 行; 触控板小增量按比例累积
        _browseCenter = M.Clamp(
            _browseCenter - e.Delta / 120.0 * 2.5, 0, _lyric.Lines.Count - 1);
        _lastWheelAt = DateTime.Now;
        _timer.Start();
        RenderLyrics(_player.Position.TotalSeconds, force: true);
        e.Handled = true;
    }

    /// <summary>
    /// 实际显示的行偏移: 浏览时停在用户滚到的位置, 停滚 2.5 秒后
    /// 平滑跳回当前行; 平时就是当前行偏移。
    /// </summary>
    double DisplayOffset(double currentOffset)
    {
        if (!_browseActive) return currentOffset;
        var now = DateTime.Now;
        if (!_returning && (now - _lastWheelAt).TotalSeconds > 2.5)
        {
            _returning = true;
            _returnFrom = _browseCenter;
            _returnStartAt = now;
        }
        if (!_returning) return _browseCenter;
        double p = (now - _returnStartAt).TotalSeconds / 0.45;
        if (p >= 1)
        {
            _browseActive = false;
            _returning = false;
            return currentOffset;
        }
        return _returnFrom + (currentOffset - _returnFrom) * Ease(p);
    }

    void SeekToLine(int line)
    {
        if (_lyric == null || !_ready) return;
        _browseActive = false;
        _returning = false;
        line = M.Clamp(line, 0, _lyric.Times.Count - 1);
        _player.Position = TimeSpan.FromSeconds(Math.Max(0, _lyric.Times[line] - 0.05));
        if (!_playing) TogglePlay();
        RenderLyrics(_player.Position.TotalSeconds, force: true);
    }

    void OnLyricCanvasClick(object sender, MouseButtonEventArgs e)
    {
        if (_lyric == null || _lyricCanvas.ActualHeight <= 0) return;
        double ch = _lyricCanvas.ActualHeight;
        double spacing = LyricSpacing(ch);
        var (offset, _, _, _) = LyricStateAt(_player.Position.TotalSeconds);
        int line = (int)Math.Round(offset + (e.GetPosition(_lyricCanvas).Y - ch / 2) / spacing);
        SeekToLine(line);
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
            _playlistBtn.Content = $"☰ 播放列表 ({_queue.Count})";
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
        _playlistBtn.Content = $"☰ 播放列表 ({_queue.Count})";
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
        ClearSongVisual();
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
                    _singEnds = singEnds;
                    _duration = duration;
                    SetSongVisual(cover, title, artist, album);
                    _status.Text = $"{artist}《{title}》歌词就绪，点歌词行可定位";
                    _ready = true;
                    _playBtn.IsEnabled = true;
                    _seek.IsEnabled = true;
                    _player.Position = TimeSpan.Zero;
                    _player.Play();
                    _playing = true;
                    _playBtn.Content = "⏸ 暂停";
                    ScheduleRenderLyrics();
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
                    _placeholder.Visibility = Visibility.Visible;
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
        if (!_seeking && dur > 0 && Math.Abs(_seek.Value - t / dur) > 0.0005)
            _seek.Value = t / dur;
        string label = $"{Fmt(t)} / {Fmt(dur)}";
        if (_timeLabel.Text != label) _timeLabel.Text = label;
    }

    // 歌词滚动跟随显示器刷新 (vsync), 不用 16ms 定时器硬刷, 帧间隔均匀才顺滑
    void OnRendering(object sender, EventArgs e)
    {
        if (!_playing && !_browseActive) return;
        RenderLyrics(_player.Position.TotalSeconds);
        UpdateDesktopLyrics();
    }

    void ToggleDesktopLyrics()
    {
        if (_deskWin != null && _deskWin.IsVisible && _deskWin.Locked)
        {
            _deskWin.SetLocked(false);
            _deskBtn.Content = "关闭桌面歌词";
            _status.Text = "桌面歌词已解锁";
            return;
        }
        if (_deskWin != null && _deskWin.IsVisible)
        {
            _deskWin.Close();
            _deskWin = null;
            _deskBtn.Content = "桌面歌词";
            return;
        }
        _deskWin = new DesktopLyricWindow();
        _deskWin.Closed += (_, _) =>
        {
            _deskWin = null;
            _deskBtn.Content = "桌面歌词";
        };
        _deskWin.Show();
        _deskBtn.Content = "关闭桌面歌词";
        UpdateDesktopLyrics(true);
    }

    string _deskCur, _deskNext;
    void UpdateDesktopLyrics(bool force = false)
    {
        if (_deskWin == null || !_deskWin.IsVisible) return;
        string cur = "", next = "";
        bool curIsTop = true;
        if (_lyric != null && _lyric.Lines.Count > 0)
        {
            double t = _player.Position.TotalSeconds;
            int i = _lyric.Times.BinarySearch(t);
            i = i >= 0 ? i : ~i - 1;
            if (i < 0) { cur = "♪ 前奏"; next = _lyric.Lines[0]; curIsTop = false; }
            else
            {
                cur = _lyric.Lines[i];
                next = i + 1 < _lyric.Lines.Count ? _lyric.Lines[i + 1] : "";
                curIsTop = i % 2 == 0;
            }
        }
        else cur = "♪ 把歌曲拖进播放页";
        if (force || cur != _deskCur || next != _deskNext)
        {
            _deskCur = cur; _deskNext = next;
            _deskWin.SetLines(cur, next, curIsTop);
        }
    }

    static string Fmt(double s) => $"{(int)(s / 60)}:{(int)(s % 60):D2}";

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
        string key = BitConverter.ToString(SHA256.Create().ComputeHash(
            Encoding.UTF8.GetBytes(
            $"{AlignVersion}|{Path.GetFullPath(file)}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}"))).Replace("-", "").Substring(0, 16);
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
            string stem = Lyrics.CleanTitle(Path.GetFileNameWithoutExtension(file));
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
        var (ct, ca, calbum, picUrl) = Lyrics.MatchMeta(
            Lyrics.CleanTitle(title), artist, info.Duration, status);
        title = Lyrics.CleanTitle(ct); artist = ca;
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
        if (!File.Exists(cover) || new FileInfo(cover).Length <= 5000)
            Lyrics.MakeFallbackCover(cover, title, artist, status);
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
            if (File.Exists(cachePath)) File.Delete(cachePath);
            File.Move(tmp, cachePath);
        }
        catch { }
        return (lyric, cover, title, artist, album, info.Duration);
    }
}


/// <summary>
/// 桌面歌词: 置顶透明小窗, 只显示两行 (当前行大字高亮 + 下一行小字),
/// 可拖动, 右上角 ✕ 关闭。双击锁定/解锁穿透太复杂, 先给拖动+关闭。
/// </summary>
public class DesktopLyricWindow : Window
{
    // KTV 式双行: 上行靠左、下行靠右, 唱到哪行哪行亮, 上下交替不滚动
    readonly TextBlock _top = MakeLine(HorizontalAlignment.Center);
    readonly TextBlock _bottom = MakeLine(HorizontalAlignment.Center);
    readonly Button _closeBtn = MakeTopBtn("✕");
    readonly Button _lockBtn = MakeTopBtn("🔒");
    readonly Button _colorBtn = MakeTopBtn("🎨");
    static readonly Color[] Palette =
    {
        Color.FromRgb(0xFF, 0xD9, 0x3D), // 黄
        Color.FromRgb(0x4D, 0xE3, 0xFF), // 青
        Color.FromRgb(0x7C, 0xFF, 0x6B), // 绿
        Color.FromRgb(0xFF, 0x7A, 0xC8), // 粉
        Color.FromRgb(0xFF, 0x9A, 0x3D), // 橙
        Colors.White,
    };
    int _colorIdx;
    Color? _customColor;
    Color _dimColor = Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF);
    (Color, Color)? _gradient;
    string _lastCur, _lastNext;
    bool _lastTop = true;
    Border _topBar;
    public bool Locked { get; private set; }

    static Button MakeTopBtn(string text) => new()
    {
        Content = text, Width = 26, Height = 26,
        Background = Brushes.Transparent,
        Foreground = Brushes.White, BorderThickness = new Thickness(0),
        FontSize = 12, Margin = new Thickness(1, 0, 1, 0),
    };

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    /// <summary>锁定 = 鼠标穿透, 不会误点/误拖; 从播放页「桌面歌词」按钮解锁。</summary>
    public void SetLocked(bool locked)
    {
        Locked = locked;
        _topBar.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        const int GWL_EXSTYLE = -20, WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000;
        int style = GetWindowLong(hwnd, GWL_EXSTYLE);
        style = locked ? style | WS_EX_TRANSPARENT | WS_EX_LAYERED
                       : style & ~WS_EX_TRANSPARENT;
        SetWindowLong(hwnd, GWL_EXSTYLE, style);
    }

    static TextBlock MakeLine(HorizontalAlignment align) => new()
    {
        FontFamily = new FontFamily("SimSun, 宋体, Noto Serif SC, serif"),
        FontSize = 21, FontWeight = FontWeights.Bold,
        HorizontalAlignment = align,
        TextTrimming = TextTrimming.CharacterEllipsis,
        Effect = new DropShadowEffect
        {
            BlurRadius = 8, ShadowDepth = 2, Color = Colors.Black, Opacity = 0.95,
        },
    };

    public DesktopLyricWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        Width = 460; Height = 82;
        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Bottom - Height - 36;
        // 记住上次关闭时的位置, 再开还在原处
        try
        {
            string posFile = PosFile();
            if (File.Exists(posFile))
            {
                var parts = File.ReadAllText(posFile).Split(',');
                if (parts.Length == 2 &&
                    double.TryParse(parts[0], out double lx) &&
                    double.TryParse(parts[1], out double ty))
                {
                    Left = M.Clamp(lx, area.Left, area.Right - 80);
                    Top = M.Clamp(ty, area.Top, area.Bottom - 40);
                }
            }
        }
        catch { }
        LocationChanged += (_, _) => SavePos();
        Closed += (_, _) => SavePos();

        _closeBtn.Click += (_, _) => Close();
        _lockBtn.Click += (_, _) => SetLocked(true);
        _colorBtn.Click += (_, _) =>
        {
            var menu = new ContextMenu();
            string[] names = { "黄", "青", "绿", "粉", "橙", "白" };
            for (int k = 0; k < Palette.Length; k++)
            {
                int idx = k;
                var item = new MenuItem
                {
                    Header = new TextBlock
                    {
                        Text = names[k], FontSize = 14,
                        Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xE8, 0xDC)),
                    },
                    Icon = new Border
                    {
                        Width = 14, Height = 14, CornerRadius = new CornerRadius(3),
                        Background = new SolidColorBrush(Palette[k]),
                    },
                };
                item.Click += (_, _) =>
                {
                    _colorIdx = idx; _customColor = null; _gradient = null;
                    SetLines(_lastCur, _lastNext, _lastTop);
                };
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
            (string, Color, Color)[] grads =
            {
                ("渐变 黄→橙", Color.FromRgb(0xFF,0xD9,0x3D), Color.FromRgb(0xFF,0x6A,0x00)),
                ("渐变 青→蓝", Color.FromRgb(0x4D,0xE3,0xFF), Color.FromRgb(0x2B,0x5C,0xFF)),
                ("渐变 粉→紫", Color.FromRgb(0xFF,0x7A,0xC8), Color.FromRgb(0x8B,0x3D,0xFF)),
                ("渐变 绿→青", Color.FromRgb(0x7C,0xFF,0x6B), Color.FromRgb(0x00,0xC8,0xC8)),
            };
            foreach (var (gname, ga, gb) in grads)
            {
                var gitem = new MenuItem
                {
                    Header = new TextBlock
                    {
                        Text = gname, FontSize = 14,
                        Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xE8, 0xDC)),
                    },
                };
                gitem.Click += (_, _) =>
                {
                    _gradient = (ga, gb); _customColor = null;
                    SetLines(_lastCur, _lastNext, _lastTop);
                };
                menu.Items.Add(gitem);
            }
            menu.Items.Add(new Separator());
            var dimMenu = new MenuItem
            {
                Header = new TextBlock
                {
                    Text = "另一行颜色", FontSize = 14,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xE8, 0xDC)),
                },
            };
            for (int k = 0; k < Palette.Length; k++)
            {
                int idx = k;
                var ditem = new MenuItem
                {
                    Header = new TextBlock
                    {
                        Text = names[k], FontSize = 14,
                        Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xE8, 0xDC)),
                    },
                    Icon = new Border
                    {
                        Width = 14, Height = 14, CornerRadius = new CornerRadius(3),
                        Background = new SolidColorBrush(Palette[k]),
                    },
                };
                ditem.Click += (_, _) =>
                {
                    _dimColor = Palette[idx];
                    SetLines(_lastCur, _lastNext, _lastTop);
                };
                dimMenu.Items.Add(ditem);
            }
            var dimCustom = new MenuItem
            {
                Header = new TextBlock
                {
                    Text = "自选调色盘…", FontSize = 14,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xE8, 0xDC)),
                },
            };
            dimCustom.Click += (_, _) => PickCustomColor(dim: true);
            dimMenu.Items.Add(dimCustom);
            menu.Items.Add(dimMenu);
            menu.Items.Add(new Separator());
            var custom = new MenuItem
            {
                Header = new TextBlock
                {
                    Text = "自选调色盘…", FontSize = 14,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xE8, 0xDC)),
                },
            };
            custom.Click += (_, _) => PickCustomColor();
            menu.Items.Add(custom);
            menu.PlacementTarget = _colorBtn;
            menu.IsOpen = true;
        };
        var topBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
        };
        topBar.Children.Add(_colorBtn);
        topBar.Children.Add(_lockBtn);
        topBar.Children.Add(_closeBtn);
        // 几个按钮和 ✕ 做成一组: 统一圆角底
        _topBar = new Border
        {
            Child = topBar,
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromArgb(0x99, 0x1A, 0x14, 0x10)),
            Padding = new Thickness(3),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
        };

        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(20, 6, 20, 6),
        };
        _bottom.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(_top);
        stack.Children.Add(_bottom);

        var grid = new Grid();
        grid.Children.Add(stack);
        grid.Children.Add(_topBar);
        Content = grid;
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
    }

    void PickCustomColor(bool dim = false)
    {
        var win = new Window
        {
            Title = "自选调色盘", Width = 380, Height = 330,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Topmost = true, ResizeMode = ResizeMode.NoResize,
        };
        var stack = new StackPanel { Margin = new Thickness(16) };
        stack.Children.Add(new TextBlock
        {
            Text = "点一个颜色", Margin = new Thickness(0, 0, 0, 10),
            FontSize = 14,
            Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xE8, 0xDC)),
        });
        // 调色盘: 12 色相 x 5 明度 + 灰阶行
        for (int row = 0; row < 6; row++)
        {
            var line = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 4),
            };
            for (int col = 0; col < 12; col++)
            {
                Color c;
                if (row == 5)
                {
                    byte g = (byte)(col * 255 / 11);
                    c = Color.FromRgb(g, g, g);
                }
                else c = HsvToColor(col * 30.0, 0.85, 1.0 - row * 0.16);
                var sw = new Button
                {
                    Width = 26, Height = 26, Margin = new Thickness(0, 0, 3, 0),
                    Background = new SolidColorBrush(c),
                    BorderThickness = new Thickness(0),
                };
                var picked = c;
                sw.Click += (_, _) =>
                {
                    if (dim) _dimColor = picked;
                    else { _customColor = picked; _gradient = null; }
                    SetLines(_lastCur, _lastNext, _lastTop);
                    win.Close();
                };
                line.Children.Add(sw);
            }
            stack.Children.Add(line);
        }
        win.Content = stack;
        win.ShowDialog();
    }

    static Color HsvToColor(double h, double sat, double val)
    {
        double c = val * sat, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = val - c;
        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0.0), < 120 => (x, c, 0.0), < 180 => (0.0, c, x),
            < 240 => (0.0, x, c), < 300 => (x, 0.0, c), _ => (c, 0.0, x),
        };
        return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255),
            (byte)((b + m) * 255));
    }

    static string PosFile() => Path.Combine(
        AppContext.BaseDirectory, "desktop-lyric-pos.txt");

    void SavePos()
    {
        try { File.WriteAllText(PosFile(), $"{Left},{Top}"); } catch { }
    }

    public void SetLines(string cur, string next, bool curIsTop)
    {
        _lastCur = cur; _lastNext = next; _lastTop = curIsTop;
        Brush bright = _gradient.HasValue
            ? new LinearGradientBrush(_gradient.Value.Item1,
                _gradient.Value.Item2, new Point(0, 0), new Point(1, 0))
            : new SolidColorBrush(_customColor ?? Palette[_colorIdx]);
        var dim = new SolidColorBrush(_dimColor);
        if (curIsTop)
        {
            _top.Text = cur ?? ""; _top.Foreground = bright;
            _bottom.Text = next ?? ""; _bottom.Foreground = dim;
        }
        else
        {
            _bottom.Text = cur ?? ""; _bottom.Foreground = bright;
            _top.Text = next ?? ""; _top.Foreground = dim;
        }
    }
}
