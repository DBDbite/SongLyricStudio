# SongLyricStudio

把一首歌的音频文件做成 **320kbps MP3（带封面）** 和 **竖屏同步歌词 MP4** 的 Windows 桌面软件。

![软件图标](assets/icon.png)

> 界面截图：`docs/screenshot.png`（待补）

## 功能

- **播放页**：顶部「播放」页签，拖入 mp3/mp4 等歌曲文件自动生成可定位歌词；画面与 MP4 制作一致（封面模糊背景、整行高亮、60fps），点歌词行跳到那句；对齐结果缓存，同一首歌第二次打开秒开；支持播放列表、上一首/下一首、进度拖动

- 拖拽或选择音频文件，支持 m4a / mp3 / flac / wav / ogg / aac / wma / opus / aiff 等常见格式（ffmpeg 解码）
- 自动读取歌名 / 歌手 / 专辑 / 封面，可手动修改；封面实时预览
- 一键生成：
  - **MP3**：320kbps，内嵌封面和元数据（标题/歌手/专辑）
  - **MP4**：1080×1920 竖屏 60fps，封面 + 歌名/歌手/专辑分区排版，当前歌词行整行高亮，唱过/没唱的低亮，0.55 秒平滑滚动过渡，前奏/间奏/尾奏歌词保持显示
  - **LRC**：修正时间歌词文件
- 全部繁体自动转简体（歌词、歌名、歌手、专辑）
- 视频质量（CQ）和歌词字号可调
- 优先 NVIDIA NVENC 硬件编码，没有独显自动回退 CPU libx264
- 深色主题界面，拖拽悬停反馈、平滑进度动画

## 歌词从哪来

优先级：

1. **内嵌歌词**（音频文件自带，带时间戳直接用，纯文本走对齐）
2. **联网搜索**：[LRCLIB](https://lrclib.net) 免费 API（无需 key），优先带时间戳的同步歌词
3. **手动粘贴**：界面里展开歌词框粘贴

纯文本歌词用 [whisper.cpp](https://github.com/ggml-org/whisper.cpp)（small+base+tiny 三模型中位数确认）做词级时间戳对齐，整行高亮的时间由此拆分。模型约 466MB+142MB+75MB，**首次需要对齐时自动下载**并缓存到 `tools/whisper/models/`，不打包进仓库。下载失败或无网时降级为均匀分布时间并明确提示不准。

## 使用方法（成品包）

1. 打开 `歌曲MP3-MP4.exe`
2. 把音频文件拖进窗口（或点「选择音频文件」）
3. 确认歌名/歌手/专辑和输出目录，点「一键生成」
4. 完成后点「打开输出文件夹」

命令行模式（自动化/测试用）：

```
歌曲MP3-MP4.exe --cli <音频文件> [--artist 歌手] [--title 歌名] [--album 专辑] [--out 输出目录] [--lyrics 歌词文件]
```

## 从源码构建

要求：.NET 8 SDK（Windows）。

```powershell
cd src/SongApp
dotnet publish -c Release -r win-x64 --self-contained true
```

发布产物旁需要放运行时工具（不进仓库，见下）：

```
歌曲MP3-MP4.exe
fonts/            NotoSerifSC-Bold.ttf、NotoSerifSC-Regular.ttf（子集字体）
tools/ffmpeg/     ffmpeg.exe、ffprobe.exe
tools/curl/       curl.exe、libcurl-x64.dll、curl-ca-bundle.crt
tools/whisper/    whisper-cli.exe 及 ggml dll；models/ggml-small.bin 首次运行下载
```

## 第三方依赖与许可证

| 依赖 | 用途 | 许可证 | 说明 |
|---|---|---|---|
| [ffmpeg](https://ffmpeg.org) | 解码/编码/封面提取 | LGPL-2.1+ / GPL（视构建） | 不打包进仓库，成品包内附或自行下载 essentials 构建 |
| [whisper.cpp](https://github.com/ggml-org/whisper.cpp) | 歌词对齐 | MIT | 程序随成品包附带；ggml-small 模型首次运行从 Hugging Face 下载，不进仓库 |
| [LRCLIB](https://lrclib.net) | 联网搜歌词 | 免费公开 API | 歌词版权归原作者，仅供个人学习使用 |
| [Noto Serif SC](https://fonts.google.com/noto/specimen/Noto+Serif+SC) | 歌词字体（子集化） | SIL OFL 1.1 | 子集字体随成品包附带 |
| [OpenCC](https://github.com/BYVoid/OpenCC) | 繁转简映射表来源 | Apache-2.0 | 映射表内嵌在程序里 |
| [curl](https://curl.se) | 联网请求（绕过本机 Schannel 问题） | curl 许可证（MIT 式） | 随成品包附带 |

软件图标（`assets/icon-source.webp`）为 AI 生成后定版：三行流动歌词线+音符、中间行玫瑰粉高亮、深色背景。

## 脚本版

仓库另附 Python 脚本版（`脚本版/song_mp3_mp4.py`），规格与软件版一致，可在云机或装好 Python/ffmpeg 的电脑上跑，见 `脚本版/说明.txt`。

## 许可证

本项目代码以 [MIT](LICENSE) 许可证开源。第三方依赖遵循各自许可证（见上表）。生成的 MP3/MP4 仅供个人使用，歌曲与歌词版权归原权利人。
