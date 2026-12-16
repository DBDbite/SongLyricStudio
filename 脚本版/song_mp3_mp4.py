#!/usr/bin/env python3
"""歌曲 MP3 + 同步歌词 MP4 流水线（规格见 ../SKILL.md）。

用法:
  ~/workspace/whisper-venv/bin/python song_mp3_mp4.py 源文件.m4a \
      --artist 张悬 --title 玫瑰色的你 --out 输出目录 \
      [--album 神的游戏] [--lrc 已有修正时间.lrc] [--char-times 字级时间.json] \
      [--small] [--zip-prefix Zhang-Xuan-Meiguise] [--skip-mp3] [--skip-mp4]

渲染加速: 文字预渲染成精灵, numpy 合成帧后管道直送 ffmpeg, 不逐帧存图;
只有唱歌/过渡期间逐帧渲染。静态段(前奏/间奏/尾奏/句间空隙, 画面不变)
只把变化的那一帧喂给编码器编码一次, 用 setpts 把它的时间戳撑满整个静态
时长(VFR); 唱歌扫光+过渡段仍是 60fps。进度条 0.5% 步进, 静态段内
进度条每步进一格才多编码一帧, 观感与逐帧编码一致。
当前行逐字卡拉OK扫光: 亮度从左到右平滑扫过每个字(字内渐变, 边缘柔和)。
"""
import argparse, bisect, difflib, json, math, re, subprocess, sys, time, zipfile
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

W, H, FPS = 1080, 1920, 60
CENTER_Y, SPACING = 1130, 98            # 当前行中心约画面 59% 高度
COVER_SIZE, COVER_Y = 380, 84
TRANS = 0.55                            # 行切换过渡秒数
CUR_SIZE, DIM_SIZE = 52, 42             # 当前行/上下行字号
# Noto Serif CJK SC (TTC 内 index=2), 衬线歌词感
FONT_BOLD = ("/usr/share/fonts/opentype/noto/NotoSerifCJK-Bold.ttc", 2)
FONT_REG = ("/usr/share/fonts/opentype/noto/NotoSerifCJK-Regular.ttc", 2)

# ---------- 繁转简 ----------
_cc = None
def t2s(text):
    global _cc
    if not text:
        return text
    if _cc is None:
        from opencc import OpenCC
        _cc = OpenCC("t2s")
    s = _cc.convert(text)
    s = s.replace("迳", "径").replace("什麽", "什么")
    s = re.sub(r"(?<![显土])著(?![作名称])", "着", s)   # 有著->有着 等
    return s

# ---------- 基础工具 ----------
def run(cmd):
    print("+", " ".join(str(c) for c in cmd[:6]), "...", flush=True)
    subprocess.run([str(c) for c in cmd], check=True)

def probe(src):
    out = subprocess.check_output(
        ["ffprobe", "-v", "error", "-show_format", "-show_streams", "-of", "json", str(src)])
    return json.loads(out)

def fmt_lrc_time(t):
    return f"[{int(t//60):02d}:{t%60:05.2f}]"

def clean_chars(s):
    return re.sub(r"[^0-9A-Za-z\u4e00-\u9fff]", "", s)

# ---------- 歌词时间: whisper 双模型对齐 (行级 + 字级) ----------
def whisper_chars(src, model_name):
    from faster_whisper import WhisperModel
    model = WhisperModel(model_name, device="cpu", compute_type="int8")
    segments, _ = model.transcribe(
        str(src), language="zh", word_timestamps=True, beam_size=5,
        condition_on_previous_text=False, vad_filter=False)
    chars = []
    for seg in segments:
        for w in (seg.words or []):
            txt = clean_chars(t2s(w.word.strip()))
            if not txt:
                continue
            step = (w.end - w.start) / len(txt)
            for i, ch in enumerate(txt):
                chars.append((ch, w.start + i * step, w.start + (i + 1) * step))
    del model
    return chars

def align_lines(lines, wchars):
    """返回 (行起始, 匹配率, 每行字级时间[(start,end)|None...])。"""
    lyric_chars, owner = [], []
    for li, line in enumerate(lines):
        for ch in clean_chars(line):
            lyric_chars.append(ch); owner.append(li)
    a = "".join(lyric_chars)
    b = "".join(c for c, _, _ in wchars)
    sm = difflib.SequenceMatcher(None, a, b, autojunk=False)
    char_time = [None] * len(a)
    for blk in sm.get_matching_blocks():
        for k in range(blk.size):
            char_time[blk.a + k] = (wchars[blk.b + k][1], wchars[blk.b + k][2])
    times, ratios, per_line = [], [], []
    for li in range(len(lines)):
        idx = [i for i, o in enumerate(owner) if o == li]
        got = [char_time[i] for i in idx if char_time[i] is not None]
        ratios.append(len(got) / max(1, len(idx)))
        times.append(got[0][0] if got else None)
        per_line.append([char_time[i] for i in idx])
    known = [i for i, t in enumerate(times) if t is not None]
    for i in range(len(times)):
        if times[i] is not None:
            continue
        prev = max([k for k in known if k < i], default=None)
        nxt = min([k for k in known if k > i], default=None)
        if prev is not None and nxt is not None:
            times[i] = times[prev] + (times[nxt] - times[prev]) * (i - prev) / (nxt - prev)
        elif prev is not None:
            times[i] = times[prev] + 4.0 * (i - prev)
        elif nxt is not None:
            times[i] = max(0.0, times[nxt] - 4.0 * (nxt - i))
        else:
            times[i] = 4.0 * i
    for i in range(1, len(times)):
        times[i] = max(times[i], times[i - 1] + 0.5)
    return times, ratios, per_line

def derive_times(src, lines):
    """small+base 双模型。返回 (行时间, 报告, 每行字级起始时间列表)。"""
    results = {}
    for name in ("small", "base"):
        t0 = time.time()
        wc = whisper_chars(src, name)
        results[name] = align_lines(lines, wc)
        print(f"whisper {name}: {len(wc)} 字, {time.time()-t0:.0f}s", flush=True)
    (ts, rs, chars_small), (tb, rb, _) = results["small"], results["base"]
    times, report, char_times = [], [], []
    for i, line in enumerate(lines):
        agree = abs(ts[i] - tb[i])
        t = (ts[i] + tb[i]) / 2 if agree <= 0.8 else ts[i]
        conf = "high" if (rs[i] >= 0.6 and agree <= 0.5) else \
               "mid" if (rs[i] >= 0.4 and agree <= 1.0) else "low"
        times.append(round(t, 2))
        report.append({"line": i + 1, "text": line, "time": round(t, 2),
                       "small": round(ts[i], 2), "base": round(tb[i], 2),
                       "match_ratio": round(rs[i], 2), "confidence": conf})
        # 字级时间取 small 模型; 缺失字在行内插值
        raw = chars_small[i]
        ct = [c[0] if c else None for c in raw]
        char_times.append(ct)
    for i in range(1, len(times)):
        times[i] = max(times[i], times[i - 1] + 0.5)
    return times, report, char_times

def parse_lrc(path):
    times, lines = [], []
    for raw in Path(path).read_text(encoding="utf-8").splitlines():
        m = re.match(r"\[(\d+):([\d.]+)\](.*)", raw.strip())
        if m and m.group(3).strip():
            times.append(int(m.group(1)) * 60 + float(m.group(2)))
            lines.append(t2s(m.group(3).strip()))
    return times, lines

def fill_char_times(lines, times, char_times, duration):
    """补齐每行字级起始时间(与 clean_chars 后的字一一对应), 并算每行唱完时间。
    char_times 可为 None(均匀插值) 或含 None 的列表。返回 (char_times, sing_ends)。"""
    n = len(lines)
    out, ends = [], []
    for i, line in enumerate(lines):
        chars = clean_chars(line)
        nxt = times[i + 1] if i + 1 < n else duration
        gap = nxt - times[i]
        est_dur = min(gap, max(2.5, 0.55 * len(chars) + 1.2))
        ct = list(char_times[i]) if char_times and char_times[i] else [None] * len(chars)
        if len(ct) != len(chars):
            ct = [None] * len(chars)
        # 已知字时间钳制 + 缺失插值
        known = [(j, v) for j, v in enumerate(ct) if v is not None]
        if known:
            for j in range(len(ct)):
                if ct[j] is not None:
                    continue
                prev = max([k for k in known if k[0] < j], default=None)
                nxtk = min([k for k in known if k[0] > j], default=None)
                if prev and nxtk:
                    ct[j] = prev[1] + (nxtk[1] - prev[1]) * (j - prev[0]) / (nxtk[0] - prev[0])
                elif prev:
                    ct[j] = prev[1] + 0.35 * (j - prev[0])
                elif nxtk:
                    ct[j] = nxtk[1] - 0.35 * (nxtk[0] - j)
            # 首字对齐行时间附近
            if abs(ct[0] - times[i]) > 1.0:
                shift = times[i] - ct[0]
                ct = [v + shift for v in ct]
            last_dur = 0.4
            if len(ct) >= 2:
                diffs = [ct[j + 1] - ct[j] for j in range(len(ct) - 1) if ct[j + 1] > ct[j]]
                if diffs:
                    last_dur = float(np.median(diffs))
            end = ct[-1] + last_dur if ct else times[i] + est_dur
        else:
            step = est_dur / max(1, len(chars))
            ct = [times[i] + j * step for j in range(len(chars))]
            end = times[i] + est_dur
        end = min(max(end, times[i] + 1.0), nxt if i + 1 < n else duration)
        out.append([round(v, 3) for v in ct])
        ends.append(round(end, 3))
    return out, ends

# ---------- 画面渲染 (精灵 + numpy 合成) ----------
_font_cache = {}
def font(spec, size):
    key = (spec, size)
    if key not in _font_cache:
        _font_cache[key] = ImageFont.truetype(spec[0], size, index=spec[1])
    return _font_cache[key]

def fit_size(text, base, max_w=940):
    size = base
    while size > 22:
        if font(FONT_BOLD, size).getlength(text) <= max_w:
            return size
        size -= 2
    return size

def make_sprite(text, size, bold=True):
    """文字 alpha 精灵: (mask float32 0..1, w, h)。"""
    f = font(FONT_BOLD if bold else FONT_REG, size)
    pad = 8
    w = int(math.ceil(f.getlength(text))) + pad * 2
    h = size + pad * 2
    img = Image.new("L", (w, h), 0)
    ImageDraw.Draw(img).text((pad, h / 2), text, font=f, fill=255, anchor="lm")
    return np.asarray(img, dtype=np.float32) / 255.0

def make_base(cover_path, title, artist, album):
    cover = Image.open(cover_path).convert("RGB")
    bg = cover.copy()
    scale = max(W / bg.width, H / bg.height)
    bg = bg.resize((int(bg.width * scale) + 1, int(bg.height * scale) + 1))
    x, y = (bg.width - W) // 2, (bg.height - H) // 2
    bg = bg.crop((x, y, x + W, y + H)).filter(ImageFilter.GaussianBlur(70))
    bg = Image.blend(bg, Image.new("RGB", (W, H), (5, 5, 8)), 0.72)
    cov = cover.resize((COVER_SIZE, COVER_SIZE), Image.LANCZOS)
    mask = Image.new("L", (COVER_SIZE, COVER_SIZE), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, COVER_SIZE, COVER_SIZE], 28, fill=255)
    shadow = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    ImageDraw.Draw(shadow).rounded_rectangle(
        [(W - COVER_SIZE) // 2, COVER_Y + 14, (W + COVER_SIZE) // 2, COVER_Y + COVER_SIZE + 14],
        28, fill=(0, 0, 0, 160))
    bg = Image.alpha_composite(bg.convert("RGBA"), shadow.filter(ImageFilter.GaussianBlur(24)))
    bg.paste(cov, ((W - COVER_SIZE) // 2, COVER_Y), mask)
    d = ImageDraw.Draw(bg)
    def center(text, cy, fnt, fill):
        d.text((W / 2, cy), text, font=fnt, fill=fill, anchor="mm")
    center(title, 560, font(FONT_BOLD, fit_size(title, 60)), (255, 255, 255, 255))
    center(artist, 626, font(FONT_REG, 38), (235, 235, 235, 255))
    center(album, 678, font(FONT_REG, 32), (190, 190, 190, 255))
    d.line([(W / 2 - 60, 716), (W / 2 + 60, 716)], fill=(200, 200, 200, 255), width=2)
    d.rounded_rectangle([90, 1796, 990, 1802], 3, fill=(90, 90, 90, 255))
    return np.asarray(bg.convert("RGB")).copy()

def paste_mask(img, mask, cx, cy, color, alpha=1.0):
    """color: 标量灰度 或 与 mask 同宽的逐列亮度数组。"""
    h, w = mask.shape
    x0, y0 = int(round(cx - w / 2)), int(round(cy - h / 2))
    x1, y1 = x0 + w, y0 + h
    ix0, iy0, ix1, iy1 = max(0, x0), max(0, y0), min(W, x1), min(H, y1)
    if ix1 <= ix0 or iy1 <= iy0:
        return
    m = mask[iy0 - y0:iy1 - y0, ix0 - x0:ix1 - x0] * alpha
    roi = img[iy0:iy1, ix0:ix1].astype(np.float32)
    if np.isscalar(color):
        col = float(color)
    else:
        col = color[ix0 - x0:ix1 - x0][None, :, None]
    a = m[:, :, None]
    img[iy0:iy1, ix0:ix1] = (roi * (1 - a) + col * a).astype(np.uint8)

class Renderer:
    def __init__(self, base, lines):
        self.base = base
        self.lines = lines
        self.dim_sprites = [make_sprite(l, fit_size(l, DIM_SIZE), bold=False) for l in lines]
        self.cur_sprites = []
        self.char_x = []   # 每行: clean 字在当前行精灵中的 [x_start, x_end] (精灵坐标)
        for l in lines:
            size = fit_size(l, CUR_SIZE)
            self.cur_sprites.append(make_sprite(l, size, bold=True))
            f = font(FONT_BOLD, size)
            # 逐字 x 位置: 按原文逐字累加宽度, 只记录 clean 字
            xs, pos = [], 8.0
            for ch in l:
                wch = f.getlength(ch)
                if clean_chars(ch):
                    xs.append((pos, pos + wch))
                pos += wch
            self.char_x.append(xs)
        self.markers = {m: make_sprite(m, 32, bold=False) for m in ("前奏", "间奏", "尾奏")}

    def frame(self, offset, highlight, marker, marker_alpha, sweep, progress):
        """sweep: (行号, 扫光 x 精灵坐标) 或 None。"""
        img = self.base.copy()
        lo = max(0, int(math.floor(offset)) - 5)
        hi = min(len(self.lines) - 1, int(math.ceil(offset)) + 5)
        for i in range(lo, hi + 1):
            dist = abs(i - offset)
            if dist > 4.6:
                continue
            y = CENTER_Y + (i - offset) * SPACING
            edge = 1.0
            if y < 770:
                edge = max(0.0, (y - 715) / 55)
            elif y > 1540:
                edge = max(0.0, (1600 - y) / 60)
            if edge <= 0.02:
                continue
            wgt = highlight.get(i, 0.0)
            dim_gray = max(38.0, 135.0 - 24.0 * dist) * edge
            if wgt < 0.02:
                paste_mask(img, self.dim_sprites[i], W / 2, y, dim_gray)
            elif wgt > 0.98:
                self._paste_current(img, i, y, sweep, edge)
            else:
                # 过渡: 低亮精灵淡出 + 当前精灵(带扫光)淡入
                paste_mask(img, self.dim_sprites[i], W / 2, y, dim_gray, alpha=1 - wgt)
                self._paste_current(img, i, y, sweep, edge, alpha=wgt)
        if marker and marker_alpha > 0.02:
            sp = self.markers[marker]
            paste_mask(img, sp, 990 - sp.shape[1] / 2, 790,
                       200.0 * marker_alpha, alpha=marker_alpha)
        # 进度条已播放部分
        pw = int(900 * min(1.0, progress))
        if pw > 0:
            img[1796:1803, 90:90 + pw] = 255
        return img

    def _paste_current(self, img, i, y, sweep, edge, alpha=1.0):
        sp = self.cur_sprites[i]
        if sweep is not None and sweep[0] == i:
            # 逐字扫光: 亮度从左到右平滑扫过, 字内渐变、边缘柔和
            xs = np.arange(sp.shape[1], dtype=np.float32)
            soft = 26.0  # 渐变带宽 px
            p = 1.0 / (1.0 + np.exp(-np.clip((sweep[1] - xs) / (soft / 4.0), -30, 30)))
            unsung = 105.0  # 当前行未唱字低亮
            color = (unsung + (255.0 - unsung) * p) * edge
            paste_mask(img, sp, W / 2, y, color, alpha=alpha)
        else:
            paste_mask(img, sp, W / 2, y, 255.0 * edge, alpha=alpha)

def ease(p):
    return p * p * (3 - 2 * p)

def state_at(t, lines, times, sing_ends, char_times, duration):
    """返回 (offset, highlight, marker, marker_alpha, sweep, 静态标志)。"""
    n = len(lines)
    i = bisect.bisect_right(times, t) - 1
    if i < 0:
        # 前奏: 第一行待唱, 扫光停在行首
        return 0.0, {}, "前奏", 1.0, None, True
    nxt = times[i + 1] if i + 1 < n else duration
    long_gap = (nxt - sing_ends[i]) > 4.0
    # 扫光 x
    def sweep_x():
        ct = char_times[i]
        if not ct:
            return None
        xs = Renderer.char_x_cache[i]
        if t <= ct[0]:
            return xs[0][0]
        if t >= sing_ends[i]:
            return xs[-1][1]
        j = bisect.bisect_right(ct, t) - 1
        j = min(j, len(ct) - 1)
        seg_end = ct[j + 1] if j + 1 < len(ct) else sing_ends[i]
        frac = (t - ct[j]) / max(0.05, seg_end - ct[j])
        return xs[j][0] + frac * (xs[j][1] - xs[j][0])
    if t < times[i] + TRANS:
        # 行切换过渡
        p = ease((t - times[i]) / TRANS)
        prev_off = float(i - 1) if i > 0 else 0.0
        offset = prev_off + (i - prev_off) * p
        hl = {i: p}
        marker, ma = None, 0.0
        if i == 0:
            marker, ma = "前奏", 1.0 - p
        else:
            prev_long = (times[i] - sing_ends[i - 1]) > 4.0
            if prev_long:
                marker, ma = "间奏", 1.0 - p
            else:
                hl[i - 1] = 1.0 - p
        return offset, hl, marker, ma, (i, sweep_x()), False
    if t <= sing_ends[i] or not long_gap:
        return float(i), {i: 1.0}, None, 0.0, (i, sweep_x()), False
    # 间奏/尾奏: 高亮淡出后静态低亮, 歌词保持显示
    marker = "间奏" if i + 1 < n else "尾奏"
    if t < sing_ends[i] + TRANS:
        p = ease((t - sing_ends[i]) / TRANS)
        return float(i), {i: 1.0 - p}, marker, p, (i, sweep_x()), False
    return float(i), {}, marker, 1.0, None, True

def frame_key(offset, hl, marker, ma, sweep, progress):
    """画面内容指纹: 相同 key 的帧像素完全一致, 只需编码一次。"""
    return (round(offset, 4),
            tuple(sorted((i, round(v, 4)) for i, v in hl.items())),
            marker, round(ma, 4),
            (sweep[0], round(sweep[1], 3)) if sweep and sweep[1] is not None else None,
            progress)

def render_video(src, cover, title, artist, album, lines, times, char_times,
                 sing_ends, duration, out_mp4, small=False):
    base = make_base(cover, title, artist, album)
    renderer = Renderer(base, lines)
    Renderer.char_x_cache = renderer.char_x
    total_frames = int(math.ceil(duration * FPS))

    # 预计算每帧状态, 找出画面真正变化的帧。静态段(前奏/间奏/尾奏/句间
    # 空隙)内画面不变, 只编码变化的那一帧, 靠时间戳撑满时长; 进度条
    # 0.5% 步进包含在 key 里, 静态段内进度条每步进一格多编码一帧,
    # 不会冻结后跳变。唱歌扫光/过渡帧逐帧变化, 仍是 60fps。
    states, fed = [], []          # fed: 喂给编码器的原始帧号
    prev_key = None
    for k in range(total_frames):
        t = k / FPS
        offset, hl, marker, ma, sweep, _static = state_at(
            t, lines, times, sing_ends, char_times, duration)
        progress = round(t / duration * 200) / 200
        states.append((offset, hl, marker, ma, sweep, progress))
        key = frame_key(offset, hl, marker, ma, sweep, progress)
        if key != prev_key:
            fed.append(k)
            prev_key = key
    if fed[-1] != total_frames - 1:
        # 末尾静态段: 补一帧重复帧落在最后一帧时刻, 否则末帧时长被截断
        fed.append(total_frames - 1)

    # setpts: 第 j 个喂入帧的呈现时间 = fed[j]/FPS。extra = fed[j]-j,
    # 只在静态段之后阶梯增加, 用 if(gte(N,...)) 累加表达。
    terms, prev_extra = [], 0
    for j, idx in enumerate(fed):
        extra = idx - j
        if extra != prev_extra:
            terms.append(f"if(gte(N\\,{j})\\,{extra - prev_extra}\\,0)")
            prev_extra = extra
    # 单个 setpts 表达式太长会触发 ffmpeg 解析上限, 拆成多个串联(每段12项)
    filters = []
    for i in range(0, max(1, len(terms)), 12):
        chunk = "+".join(terms[i:i + 12])
        if i == 0:
            filters.append("setpts='(N" + ("+" + chunk if chunk else "") + f")/{FPS}/TB'")
        else:
            filters.append(f"setpts='PTS+({chunk})/{FPS}/TB'")
    vf = ",".join(filters) + (",scale=720:1280" if small else "")
    cmd = ["ffmpeg", "-y", "-v", "error",
           "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{W}x{H}", "-r", str(FPS),
           "-i", "-", "-i", str(src), "-map", "0:v", "-map", "1:a",
           "-vf", vf, "-fps_mode", "vfr", "-t", f"{duration:.3f}",
           "-c:v", "libx264", "-preset", "veryfast",
           # 画面以静止文字为主, 关掉昂贵的运动估计分区不掉画质(SSIM 实测
           # 与默认 veryfast 差 <0.0002), 编码快约 13%
           "-x264-params", "me=dia:subme=1:partitions=none:trellis=0",
           "-crf", "27" if small else "20", "-pix_fmt", "yuv420p"]
    cmd += (["-c:a", "aac", "-b:a", "128k"] if small else ["-c:a", "copy"])
    cmd += ["-movflags", "+faststart", str(out_mp4)]
    print(f"+ ffmpeg 管道编码 (喂入 {len(fed)}/{total_frames} 帧, "
          f"静态段省编码 {total_frames - len(fed)} 帧) ...", flush=True)
    proc = subprocess.Popen(cmd, stdin=subprocess.PIPE)
    t0 = time.time()
    try:
        for idx in fed:
            offset, hl, marker, ma, sweep, progress = states[idx]
            img = renderer.frame(offset, hl, marker, ma, sweep, progress)
            proc.stdin.write(img.tobytes())
    except BrokenPipeError:
        pass
    finally:
        try:
            proc.stdin.close()
        except BrokenPipeError:
            pass
    proc.wait()
    if proc.returncode != 0:
        sys.exit(f"ffmpeg 编码失败 rc={proc.returncode}")
    print(f"渲染+编码 喂入 {len(fed)} 帧 (时间轴 {total_frames} 帧@60fps) "
          f"用时 {time.time()-t0:.1f}s", flush=True)

# ---------- 主流程 ----------
def main():
    ap = argparse.ArgumentParser(description="歌曲 MP3 + 同步歌词 MP4")
    ap.add_argument("src")
    ap.add_argument("--artist", required=True)
    ap.add_argument("--title", required=True)
    ap.add_argument("--album", default=None)
    ap.add_argument("--out", required=True)
    ap.add_argument("--lrc", default=None, help="复用已有修正时间 .lrc, 跳过 whisper")
    ap.add_argument("--char-times", default=None, help="复用字级时间 json (逐字扫光)")
    ap.add_argument("--small", action="store_true", help="小文件版 720x1280, 仅用户嫌下载慢时")
    ap.add_argument("--zip-prefix", default=None)
    ap.add_argument("--skip-mp3", action="store_true")
    ap.add_argument("--skip-mp4", action="store_true")
    args = ap.parse_args()

    src, out = Path(args.src), Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    artist, title = t2s(args.artist), t2s(args.title)
    info = probe(src)
    tags = info["format"].get("tags", {})
    duration = float(info["format"]["duration"])
    album = t2s(args.album or tags.get("album", ""))
    print(f"{artist}《{title}》专辑《{album}》时长 {duration:.1f}s")

    cover = out / "cover.jpg"
    has_pic = any(s.get("disposition", {}).get("attached_pic") for s in info["streams"])
    if has_pic:
        run(["ffmpeg", "-y", "-v", "error", "-i", src, "-map", "0:v:0",
             "-frames:v", "1", cover])
    else:
        Image.new("RGB", (1200, 1200), (30, 30, 36)).save(cover)
        print("警告: 源文件无内嵌封面, 用了纯色占位图")

    base_name = f"{artist} - {title}"
    mp3 = out / f"{base_name}.mp3"
    if not args.skip_mp3:
        run(["ffmpeg", "-y", "-v", "error", "-i", src, "-i", cover,
             "-map", "0:a", "-map", "1:v", "-c:a", "libmp3lame", "-b:a", "320k",
             "-c:v", "mjpeg", "-disposition:v", "attached_pic",
             "-metadata", f"title={title}", "-metadata", f"artist={artist}",
             "-metadata", f"album={album}", "-id3v2_version", "3", mp3])
        print(f"MP3: {mp3} ({mp3.stat().st_size/1e6:.1f}MB)")

    char_times = None
    if args.lrc:
        times, lines = parse_lrc(args.lrc)
        print(f"复用 .lrc: {len(lines)} 行")
        if args.char_times:
            data = json.loads(Path(args.char_times).read_text(encoding="utf-8"))
            char_times = [d["char_times"] for d in data["lines"]]
    else:
        raw = tags.get("lyrics", "")
        lines = [t2s(l.strip()) for l in raw.splitlines() if l.strip()]
        if not lines:
            sys.exit("源文件无内嵌歌词, 需要用户提供歌词文本或 .lrc")
        times, report, char_times = derive_times(src, lines)
        (out / "alignment-report.json").write_text(
            json.dumps(report, ensure_ascii=False, indent=1), encoding="utf-8")
        low = [r for r in report if r["confidence"] == "low"]
        print(f"对齐完成 {len(lines)} 行; 低置信 {len(low)} 行: "
              + ", ".join(f"第{r['line']}行@{r['time']}s" for r in low))
    char_times, sing_ends = fill_char_times(lines, times, char_times, duration)
    # 字级时间 sidecar (.lrc 仍行级)
    (out / f"{base_name}-字级时间.json").write_text(json.dumps(
        {"lines": [{"text": l, "start": t, "end": e, "char_times": ct}
                   for l, t, e, ct in zip(lines, times, sing_ends, char_times)]},
        ensure_ascii=False, indent=1), encoding="utf-8")
    lrc = out / f"{base_name}-修正时间.lrc"
    with open(lrc, "w", encoding="utf-8") as f:
        f.write(f"[ti:{title}]\n[ar:{artist}]\n[al:{album}]\n")
        for t, line in zip(times, lines):
            f.write(f"{fmt_lrc_time(t)}{line}\n")

    mp4 = out / f"{base_name}-同步歌词{'-小文件' if args.small else ''}.mp4"
    if not args.skip_mp4:
        render_video(src, cover, title, artist, album, lines, times,
                     char_times, sing_ends, duration, mp4, small=args.small)
        print(f"MP4: {mp4} ({mp4.stat().st_size/1e6:.1f}MB)")

    prefix = args.zip_prefix or base_name
    for media, suffix in ((mp3, "MP3"), (mp4, "MP4")):
        if media.exists():
            zp = out / f"{prefix}-{suffix}{'-small' if args.small and suffix=='MP4' else ''}.zip"
            with zipfile.ZipFile(zp, "w", zipfile.ZIP_DEFLATED) as z:
                z.write(media, media.name)
            print(f"ZIP: {zp} ({zp.stat().st_size/1e6:.1f}MB)")

if __name__ == "__main__":
    main()
