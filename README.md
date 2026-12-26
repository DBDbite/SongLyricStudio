# SongLyricStudio v1.1.11

把一首歌的音频文件做成 **320kbps MP3（带封面和内嵌同步歌词）** 和 **竖屏同步歌词 MP4** 的桌面软件，提供 Windows 与 Linux 两个版本。

![软件图标](assets/icon.png)

![界面截图](docs/screenshot.png)

## 下载

成品包在 [Releases](https://github.com/DBDbite/SongLyricStudio/releases) 页面：

- **Windows**：`SongLyricStudio-v1.1.11-windows.zip`，解压即用（自带 ffmpeg、curl、faster-whisper 引擎与 small 模型、字体）
- **Linux**：`SongLyricStudio-v1.1.11-linux.zip`，解压后运行 `song-lyric-studio`；需系统装有 ffmpeg / ffprobe / curl，歌词对齐需 faster-whisper 环境（见包内说明）

## 功能

- **找 MV**：播放页「🎬 找MV」按钮找正在播歌曲的原唱 MV，网易云官方 MV / B站 / YouTube 候选（有的 MV 只有国外有），Apple Music 官方 MV 标注需登录排后（翻唱/歌词版/现场降权），点候选在软件里直接播放（WebView2 内嵌播放器），本地播放自动暂停；Linux 版命令行 `--find-mv <歌手> <歌名>` 列候选
- **播放模式与桌面歌词**：顺序播放/单曲循环一键切换；桌面歌词置顶透明小窗 KTV 式两行（上行靠左下行靠右，唱到哪行哪行亮，交替不滚动），可拖动
- **播放页**：顶部「播放」页签，拖入 mp3/mp4 等歌曲文件自动生成可定位歌词；电脑端按窗口比例自适应排版（左封面/右歌词，播放列表做成按钮点开从右侧弹出，封面与歌词字号随窗口缩放，不套用手机竖屏版式；封面模糊背景铺满、整行高亮、0.45 秒过渡起句时启动、零提前、只变亮度不闪），点歌词行跳到那句，鼠标滚轮可滚动查看前后歌词、停滚约 2.5 秒后自动平滑跳回当前行；同步完成前不播放、就绪自动播；同步结果存在软件目录「歌词缓存」文件夹（与输出分开），下次打开直接用；支持播放列表、上一首/下一首、进度拖动

- 拖拽或选择音频文件，支持 m4a / mp3 / flac / wav / ogg / aac / wma / opus / aiff 等常见格式（ffmpeg 解码）
- 自动读取歌名 / 歌手 / 专辑 / 封面，可手动修改；封面实时预览
- 一键生成：
  - **MP3**：320kbps，内嵌封面、元数据（标题/歌手/专辑）和同步歌词（LRC 文本写入 ID3 USLT，播放器可直接显示）
  - **MP4**：1080×1920 竖屏 60fps，封面 + 歌名/歌手/专辑分区排版，当前歌词行整行高亮，唱过/没唱的低亮，0.45 秒过渡起句时启动、零提前，歌词不跑在曲前面、当前行与上下行同字号只变亮度，前奏/间奏/尾奏歌词保持显示
  - **LRC**：修正时间歌词文件
- 视频质量（最高画质（推荐）/高画质/均衡/小文件优先）和帧率（24/30/60，默认 60）可调，歌词字号可调
- 优先 NVIDIA NVENC 硬件编码，没有独显自动回退 CPU libx264
- 暖墨底 + 玫瑰粉→琥珀渐变的自有设计，三步流程布局（选歌 → 歌曲信息/歌词 → 导出），Windows 与 Linux 同一套视觉
- Linux 版（Avalonia）与 Windows 版（WPF）共享核心流水线；Linux 版无播放页，带命令行模式方便自动化

## 歌词从哪来

优先级：

1. **同目录歌词文件**（`<歌名>-修正时间.lrc` / `<歌名>.lrc`）
2. **内嵌歌词**（音频文件自带，带时间戳直接用，纯文本走对齐）
3. **联网搜索**：网易云 → 酷狗 → [LRCLIB](https://lrclib.net)（海外公开源，国内下架歌手靠它）→ GD音乐台聚合多源（netease/tencent/joox/kuwo，第三方接口失效自动回落）；每源取多份候选逐份与转写核对
4. **手动粘贴/拖入**：界面歌词框粘贴或拖入 .txt/.lrc

歌名/歌手/专辑/封面自动匹配：歌名先清洗「（1）」等重名后缀；拼音、英文名、艺名自动规范为中文名（iTunes 台湾区 + LRCLIB + GD音乐台 + 网易云多源凑齐歌手/专辑/封面，跳过翻唱版），原文件没歌手信息时接受匹配到的歌手，封面匹配不到生成带歌名歌手的兜底封面，永远不空；全部繁体自动转简体。已知歌手时歌手对不上的同名翻唱版不许顶替原唱；联网歌词逐份核对匹配率和时间偏移，时间轴是别的版本时保留正确文本、用转写时间重新对齐校对错字，全部搜不到才用模型转写歌词并明确警告，不再串版。

纯文本歌词用 [faster-whisper](https://github.com/SYSTRAN/faster-whisper)（small 模型，约 483MB，随成品包附带在 `tools/fw/`，不进仓库）做词级时间戳对齐，整行高亮的时间由此拆分。引擎缺失时降级 whisper.cpp，再不行降级为均匀分布时间并明确提示不准。

## 使用方法（成品包）

1. 打开 `歌曲MP3-MP4.exe`
2. 把音频文件拖进窗口（或点「选择音频文件」）
3. 确认歌名/歌手/专辑，点「导出 MP3」或「导出同步歌词 MP4」（输出分别在软件目录 `输出/MP3`、`输出/MP4`，可改）
4. 完成后点「打开输出文件夹」

命令行模式（自动化/测试用）：

```
歌曲MP3-MP4.exe --cli <音频文件> [--artist 歌手] [--title 歌名] [--album 专辑] [--out 输出目录] [--lyrics 歌词文件]
```

## 从源码构建

要求：.NET 8 SDK。

Windows 版：

```powershell
cd src/SongApp
dotnet publish -c Release -r win-x64 --self-contained true
```

Linux 版：

```bash
cd src/SongApp.Linux
dotnet publish -c Release -r linux-x64 --self-contained true
```

发布产物旁需要放运行时工具（不进仓库，见下）：

```
歌曲MP3-MP4.exe
fonts/            NotoSerifSC-Bold.ttf、NotoSerifSC-Regular.ttf（子集字体）
tools/ffmpeg/     ffmpeg.exe、ffprobe.exe
tools/curl/       curl.exe、libcurl-x64.dll、curl-ca-bundle.crt
tools/fw/         faster-whisper 引擎（嵌入式 Python）+ small 模型，随成品包附带
```

## 第三方依赖与许可证

| 依赖 | 用途 | 许可证 | 说明 |
|---|---|---|---|
| [ffmpeg](https://ffmpeg.org) | 解码/编码/封面提取 | LGPL-2.1+ / GPL（视构建） | 不打包进仓库，成品包内附或自行下载 essentials 构建 |
| [faster-whisper](https://github.com/SYSTRAN/faster-whisper) | 歌词对齐 | MIT | 引擎与 small 模型随成品包附带，不进仓库 |
| 网易云 / 酷狗 / [LRCLIB](https://lrclib.net) | 联网搜歌词 | 各平台公开接口 | 歌词版权归原作者，仅供个人学习使用 |
| iTunes Search API | 歌名/歌手/专辑/封面匹配 | 免费公开 API | 台湾区优先 |
| [Noto Serif SC](https://fonts.google.com/noto/specimen/Noto+Serif+SC) | 歌词字体（子集化） | SIL OFL 1.1 | 子集字体随成品包附带 |
| [OpenCC](https://github.com/BYVoid/OpenCC) | 繁转简映射表来源 | Apache-2.0 | 映射表内嵌在程序里 |
| [curl](https://curl.se) | 联网请求（绕过本机 Schannel 问题） | curl 许可证（MIT 式） | 随成品包附带 |

软件图标（`assets/icon-source.webp`）为 AI 生成后定版：三行流动歌词线+音符、中间行玫瑰粉高亮、深色背景。

## 脚本版

仓库另附 Python 脚本版（`脚本版/song_mp3_mp4.py`），规格与软件版一致：三版统一整行高亮、0.45 秒过渡起句时启动零提前、当前行与上下行同字号只变亮度，可在云机或装好 Python/ffmpeg 的电脑上跑，见 `脚本版/说明.txt`。

## 许可证

本项目代码以 [MIT](LICENSE) 许可证开源。第三方依赖遵循各自许可证（见上表）。生成的 MP3/MP4 仅供个人使用，歌曲与歌词版权归原权利人。
