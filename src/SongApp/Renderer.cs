using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace SongApp;

/// <summary>
/// 版式与脚本版一致: 1080x1920, 封面380px顶部圆角, 歌名/歌手/专辑各一行+分隔线,
/// 当前行与上下行同为48px粗体、只变亮度, 0.45s过渡起句时启动、零提前, 间奏歌词保持显示。
/// 渲染: 文字预渲染成 alpha 精灵, 字节数组并行合成 (WPF 逐帧光栅太慢)。
/// 必须在 STA 线程创建 (字体/位图), 合成本身可多线程。
/// </summary>
public class Renderer
{
    public const int W = 1080, H = 1920, FPS = 60;
    const double CenterY = 1130, Spacing = 98, CoverSize = 380, CoverY = 84, Trans = 0.45, Lead = 0.0;
    readonly double _curSize, _dimSize;

    readonly List<string> _lines;
    readonly List<double> _times, _singEnds;
    readonly List<double[]> _charTimes;
    readonly double _duration;
    readonly GlyphTypeface _bold, _regular;
    readonly byte[] _base; // BGRA
    readonly List<Sprite> _dim = new(), _cur = new();
    readonly Dictionary<string, Sprite> _markers = new();
    public byte[] FrameBuffer = new byte[W * H * 4];
    string _prevKey;
    bool _firstFrame = true;

    class Sprite
    {
        public byte[] Alpha; // w*h, 0..255
        public int Width, Height;
        public List<(double, double)> CharX = new();
    }

    public Renderer(string coverPath, string title, string artist, string album,
        List<string> lines, List<double> times, List<double[]> charTimes,
        List<double> singEnds, double duration, double lyricScale = 1.0)
    {
        _curSize = 48 * lyricScale;
        _dimSize = 48 * lyricScale;
        _lines = lines; _times = times; _charTimes = charTimes;
        _singEnds = singEnds; _duration = duration;
        _bold = LoadTypeface(Tools.FontBold);
        _regular = LoadTypeface(Tools.FontRegular);
        _base = MakeBase(coverPath, title, artist, album);
        foreach (var line in lines)
        {
            _dim.Add(MakeSprite(line, FitSize(line, _dimSize), _bold));
            _cur.Add(MakeSprite(line, FitSize(line, _curSize), _bold));
        }
        foreach (var m in new[] { "前奏", "间奏", "尾奏" })
            _markers[m] = MakeSprite(m, 32, _regular);
    }

    static GlyphTypeface LoadTypeface(string path)
    {
        if (File.Exists(path))
        {
            try { return new GlyphTypeface(new Uri(Path.GetFullPath(path), UriKind.Absolute)); }
            catch { }
        }
        var family = new FontFamily("Microsoft YaHei");
        foreach (var tf in family.GetTypefaces())
            if (tf.TryGetGlyphTypeface(out var gt)) return gt;
        throw new Exception("找不到可用字体");
    }

    double TextWidth(string text, GlyphTypeface gt, double size)
    {
        double w = 0;
        foreach (char c in text)
            w += gt.CharacterToGlyphMap.TryGetValue(c, out ushort g)
                ? gt.AdvanceWidths[g] * size : size;
        return w;
    }

    double FitSize(string text, double baseSize, double maxW = 940)
    {
        double size = baseSize;
        while (size > 22 && TextWidth(text, _bold, size) > maxW) size -= 2;
        return size;
    }

    GlyphRun MakeRun(string text, GlyphTypeface gt, double size, Point origin)
    {
        var glyphs = new List<ushort>();
        var advances = new List<double>();
        foreach (char c in text)
        {
            if (!gt.CharacterToGlyphMap.TryGetValue(c, out ushort g))
                gt.CharacterToGlyphMap.TryGetValue('□', out g);
            glyphs.Add(g);
            advances.Add(gt.AdvanceWidths[g] * size);
        }
        return new GlyphRun(gt, 0, false, size, 1.0f, glyphs, origin, advances,
            null, null, null, null, null, null);
    }

    Sprite MakeSprite(string text, double size, GlyphTypeface gt)
    {
        double pad = 8;
        int w = (int)Math.Ceiling(TextWidth(text, gt, size)) + (int)pad * 2;
        int h = (int)size + (int)pad * 2;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawGlyphRun(Brushes.White,
                MakeRun(text, gt, size, new Point(pad, h / 2.0 + size * 0.35)));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var px = new byte[w * h * 4];
        rtb.CopyPixels(px, w * 4, 0);
        var alpha = new byte[w * h];
        for (int i = 0; i < alpha.Length; i++) alpha[i] = px[i * 4 + 3];
        var sprite = new Sprite { Alpha = alpha, Width = w, Height = h };
        double pos = pad;
        foreach (char c in text)
        {
            double cw = gt.CharacterToGlyphMap.TryGetValue(c, out ushort g)
                ? gt.AdvanceWidths[g] * size : size;
            if (Lyrics.CleanChars(c.ToString()).Length > 0)
                sprite.CharX.Add((pos, pos + cw));
            pos += cw;
        }
        return sprite;
    }

    byte[] MakeBase(string coverPath, string title, string artist, string album)
    {
        var cover = new BitmapImage();
        cover.BeginInit();
        cover.UriSource = new Uri(Path.GetFullPath(coverPath), UriKind.Absolute);
        cover.CacheOption = BitmapCacheOption.OnLoad;
        cover.EndInit();
        cover.Freeze();

        double scale = Math.Max((double)W / cover.PixelWidth, (double)H / cover.PixelHeight);
        var bgVisual = new DrawingVisual { Effect = new BlurEffect { Radius = 70 } };
        using (var dc = bgVisual.RenderOpen())
        {
            double bw = cover.PixelWidth * scale, bh = cover.PixelHeight * scale;
            dc.DrawImage(cover, new Rect((W - bw) / 2, (H - bh) / 2, bw, bh));
        }
        var bgRtb = new RenderTargetBitmap(W, H, 96, 96, PixelFormats.Pbgra32);
        bgRtb.Render(bgVisual);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(bgRtb, new Rect(0, 0, W, H));
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(184, 5, 5, 8)), null,
                new Rect(0, 0, W, H));
            var coverRect = new Rect((W - CoverSize) / 2, CoverY, CoverSize, CoverSize);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)), null,
                new Rect(coverRect.X, coverRect.Y + 14, CoverSize, CoverSize), 28, 28);
            dc.PushClip(new RectangleGeometry(coverRect, 28, 28));
            dc.DrawImage(cover, coverRect);
            dc.Pop();
            DrawCentered(dc, title, 560, _bold, FitSize(title, 60), Colors.White);
            DrawCentered(dc, artist, 626, _regular, 38, Color.FromRgb(235, 235, 235));
            if (!string.IsNullOrEmpty(album))
                DrawCentered(dc, album, 678, _regular, 32, Color.FromRgb(190, 190, 190));
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromRgb(200, 200, 200)), 2),
                new Point(W / 2.0 - 60, 716), new Point(W / 2.0 + 60, 716));
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(90, 90, 90)), null,
                new Rect(90, 1796, 900, 6), 3, 3);
        }
        var rtb = new RenderTargetBitmap(W, H, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var bytes = new byte[W * H * 4];
        rtb.CopyPixels(bytes, W * 4, 0);
        // Pbgra 预乘 -> 直通 alpha (背景不透明, A=255, 直接可用)
        return bytes;
    }

    void DrawCentered(DrawingContext dc, string text, double cy,
        GlyphTypeface gt, double size, Color color)
    {
        double tw = TextWidth(text, gt, size);
        dc.DrawGlyphRun(new SolidColorBrush(color),
            MakeRun(text, gt, size, new Point((W - tw) / 2, cy + size * 0.35)));
    }

        // 梯形速度曲线: 峰值速度1.22/T（smoothstep为1.5/T），换行帧间变化更小
    static double Ease(double p)
    {
        const double a = 0.18, vmax = 1.0 / (1.0 - a);
        if (p < a) return vmax * p * p / (2 * a);
        if (p > 1 - a) return 1.0 - vmax * (1 - p) * (1 - p) / (2 * a);
        return vmax * (p - a / 2);
    }

    (double, Dictionary<int, double>, string, double, int, double, bool) StateAt(double t)
    {
        int n = _lines.Count;
        int i = _times.BinarySearch(t);
        i = i >= 0 ? i : ~i - 1;
        // 行切换过渡起句时才启动、共0.45s，零提前：模型对齐到哪，
        // 歌词从哪开始动；前奏/间奏标记从起句开始0.30s淡出
        double MarkerAlpha(int idx) =>
            Math.Clamp(1.0 - (t - _times[idx]) / 0.30, 0, 1);
        (double, Dictionary<int, double>, string, double, int, double, bool) Transition(int idx)
        {
            double p = Ease((t - (_times[idx] - Lead)) / Trans);
            if (idx == 0) return (0, new() { [0] = p }, "前奏", MarkerAlpha(0), 0, -1, false);
            double offset = (idx - 1) + p;
            if (_times[idx] - _singEnds[idx - 1] > 4.0)
                return (offset, new() { [idx] = p }, "间奏", MarkerAlpha(idx), idx, -1, false);
            return (offset, new() { [idx - 1] = 1 - p, [idx] = p }, null, 0, idx, -1, false);
        }
        if (i >= 0 && t < _times[i] - Lead + Trans) return Transition(i);
        if (i + 1 < n && t >= _times[i + 1] - Lead) return Transition(i + 1);
        if (i < 0) return (0, new(), "前奏", 1.0, -1, 0, true);
        double next = i + 1 < n ? _times[i + 1] : _duration;
        bool longGap = next - _singEnds[i] > 4.0;
        if (t <= _singEnds[i] || !longGap)
            return (i, new() { [i] = 1.0 }, null, 0, i, -1, false);
        string mk = i + 1 < n ? "间奏" : "尾奏";
        if (t < _singEnds[i] + Trans)
        {
            double p = Ease((t - _singEnds[i]) / Trans);
            return (i, new() { [i] = 1 - p }, mk, p, i, -1, false);
        }
        return (i, new(), mk, 1.0, -1, 0, true);
    }

    /// <summary>渲染 t 时刻帧到 FrameBuffer (BGRA)。静态复用时返回 false。</summary>
    public bool RenderFrame(double t)
    {
        var (offset, hl, marker, ma, sweepLine, sweepX, isStatic) = StateAt(t);
        double progress = Math.Round(t / _duration * 200) / 200;
        string key = isStatic ? $"{offset:F3}|{marker}|{progress:F3}" : null;
        if (key != null && key == _prevKey) return false;
        _prevKey = key;

        // 只恢复会变的区域: 歌词区 + 进度条 (其余行与底图一致, 上一帧已是底图)
        if (_firstFrame)
        {
            Buffer.BlockCopy(_base, 0, FrameBuffer, 0, _base.Length);
            _firstFrame = false;
        }
        else
        {
            Buffer.BlockCopy(_base, 690 * W * 4, FrameBuffer, 690 * W * 4, (1660 - 690) * W * 4);
            Buffer.BlockCopy(_base, 1790 * W * 4, FrameBuffer, 1790 * W * 4, 20 * W * 4);
        }
        int lo = Math.Max(0, (int)Math.Floor(offset) - 5);
        int hi = Math.Min(_lines.Count - 1, (int)Math.Ceiling(offset) + 5);
        for (int i = lo; i <= hi; i++)
        {
            double dist = Math.Abs(i - offset);
            if (dist > 4.6) continue;
            double y = CenterY + (i - offset) * Spacing;
            double edge = 1.0;
            if (y < 840) edge = Math.Max(0, (y - 762) / 78); // 上沿淡入区在分隔线(716)下方, 字顶不压线
            else if (y > 1540) edge = Math.Max(0, (1600 - y) / 60);
            if (edge <= 0.02) continue;
            double wgt = hl.TryGetValue(i, out var w) ? w : 0;
            double dimGray = Math.Max(30.0, 105.0 - 20.0 * dist) * edge;
            if (wgt < 0.02)
            {
                Paste(_dim[i], y, dimGray, 1.0, -1);
            }
            else if (wgt > 0.98)
            {
                Paste(_cur[i], y, 255.0 * edge, 1.0, sweepLine == i ? sweepX : -1);
            }
            else
            {
                // 过渡: 单精灵缩放+变亮, 不叠大小两张精灵 (叠加会重影闪烁)
                double ratio = (double)_dim[i].Width / Math.Max(1, _cur[i].Width);
                double scale = ratio + (1.0 - ratio) * wgt;
                double gray = dimGray + (255.0 * edge - dimGray) * wgt;
                PasteScaled(_cur[i], y, gray, scale,
                    sweepLine == i ? sweepX * scale : -1);
            }
        }
        if (marker != null && ma > 0.02)
            Paste(_markers[marker], 790, 200.0 * ma, ma, -1, rightAlignX: 990);
        int pw = (int)(900 * Math.Min(1.0, progress));
        for (int row = 1796; row < 1802; row++)
            for (int x = 90; x < 90 + pw; x++)
            {
                int idx = (row * W + x) * 4;
                FrameBuffer[idx] = FrameBuffer[idx + 1] = FrameBuffer[idx + 2] = 255;
            }
        return true;
    }

    /// <summary>过渡帧: 精灵按 scale 缩放贴到中心 y (双线性采样)。</summary>
    void PasteScaled(Sprite sp, double cy, double gray, double scale, double sweepX)
    {
        int dw = Math.Max(1, (int)Math.Round(sp.Width * scale));
        int dh = Math.Max(1, (int)Math.Round(sp.Height * scale));
        int x0 = (int)Math.Round((W - dw) / 2.0);
        int y0 = (int)Math.Round(cy - dh / 2.0);
        float[] colGray = null;
        if (sweepX >= 0)
        {
            colGray = new float[dw];
            double soft = 40.0 * scale;
            for (int x = 0; x < dw; x++)
            {
                double p = 1.0 / (1.0 + Math.Exp(
                    -Math.Clamp((sweepX - soft / 2 - x) / (soft / 4.0), -30, 30)));
                colGray[x] = (float)((105.0 + (255.0 - 105.0) * p) * (gray / 255.0));
            }
        }
        var fb = FrameBuffer;
        var alphaArr = sp.Alpha;
        Parallel.For(0, dh, row =>
        {
            int yy = y0 + row;
            if (yy < 0 || yy >= H) return;
            double sy = (row + 0.5) / scale - 0.5;
            int yA = Math.Clamp((int)Math.Floor(sy), 0, sp.Height - 1);
            int yB = Math.Min(yA + 1, sp.Height - 1);
            double fy = Math.Clamp(sy - yA, 0, 1);
            int dstBase = yy * W * 4;
            for (int x = 0; x < dw; x++)
            {
                double sx = (x + 0.5) / scale - 0.5;
                int xA = Math.Clamp((int)Math.Floor(sx), 0, sp.Width - 1);
                int xB = Math.Min(xA + 1, sp.Width - 1);
                double fx = Math.Clamp(sx - xA, 0, 1);
                double a8 = alphaArr[yA * sp.Width + xA] * (1 - fx) * (1 - fy)
                          + alphaArr[yA * sp.Width + xB] * fx * (1 - fy)
                          + alphaArr[yB * sp.Width + xA] * (1 - fx) * fy
                          + alphaArr[yB * sp.Width + xB] * fx * fy;
                if (a8 < 1) continue;
                int xx = x0 + x;
                if (xx < 0 || xx >= W) continue;
                float a = (float)(a8 / 255.0);
                float g = colGray != null ? colGray[x] : (float)gray;
                int idx = dstBase + xx * 4;
                float inv = 1 - a;
                fb[idx] = (byte)(fb[idx] * inv + g * a);
                fb[idx + 1] = (byte)(fb[idx + 1] * inv + g * a);
                fb[idx + 2] = (byte)(fb[idx + 2] * inv + g * a);
            }
        });
    }

    /// <summary>把精灵以灰度 gray、透明度 alpha 贴到中心 y。sweepX 恒为 -1，整行高亮。</summary>
    void Paste(Sprite sp, double cy, double gray, double alpha, double sweepX,
        double rightAlignX = -1)
    {
        int x0 = rightAlignX > 0
            ? (int)Math.Round(rightAlignX - sp.Width)
            : (int)Math.Round((W - sp.Width) / 2.0);
        int y0 = (int)Math.Round(cy - sp.Height / 2.0);
        // 逐列灰度(整行高亮时 sweepX=-1 不走此路)
        float[] colGray = null;
        if (sweepX >= 0)
        {
            colGray = new float[sp.Width];
            double soft = 40.0;
            for (int x = 0; x < sp.Width; x++)
            {
                double p = 1.0 / (1.0 + Math.Exp(
                    -Math.Clamp((sweepX - soft / 2 - x) / (soft / 4.0), -30, 30)));
                colGray[x] = (float)((105.0 + (255.0 - 105.0) * p) * (gray / 255.0));
            }
        }
        var fb = FrameBuffer;
        var alphaArr = sp.Alpha;
        Parallel.For(0, sp.Height, row =>
        {
            int yy = y0 + row;
            if (yy < 0 || yy >= H) return;
            int srcBase = row * sp.Width;
            int dstBase = yy * W * 4;
            for (int x = 0; x < sp.Width; x++)
            {
                byte a8 = alphaArr[srcBase + x];
                if (a8 == 0) continue;
                int xx = x0 + x;
                if (xx < 0 || xx >= W) continue;
                float a = a8 / 255f * (float)alpha;
                float g = colGray != null ? colGray[x] : (float)gray;
                int idx = dstBase + xx * 4;
                float inv = 1 - a;
                fb[idx] = (byte)(fb[idx] * inv + g * a);
                fb[idx + 1] = (byte)(fb[idx + 1] * inv + g * a);
                fb[idx + 2] = (byte)(fb[idx + 2] * inv + g * a);
            }
        });
    }
}
