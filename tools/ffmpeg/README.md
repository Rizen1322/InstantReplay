# Минимальная сборка FFmpeg для Aura

`ffmpeg.exe` собран из исходников **FFmpeg 7.1.1** под Windows x64 (MinGW-w64, gcc 16.2).
Сборка **LGPL 2.1+**, без GPL-компонентов (libx264/libx265 не включены).

Зачем свой бинарник: Windows без HEVC-расширения не декодирует записи Aura
(HEVC Main10), а полный ffmpeg весит ~100 МБ. Здесь только нужное:

- декодеры: HEVC, H.264, AAC, MP3 (плюс аппаратные `hevc_nvdec`/`h264_nvdec`);
- энкодеры: `h264_nvenc`, `hevc_nvenc`, AAC, `mpeg4` (запасной без GPU);
- демуксеры: MP4/MOV, Matroska (MKV);
- муксер: MP4;
- фильтры: scale, pad, setsar, fps, format, concat, color, setpts/asetpts,
  hwdownload, hwupload, atrim, adelay, amix, volume, aresample, aformat,
  alimiter, apad, anullsrc, anull;
- протоколы: file, pipe.

Источники: https://ffmpeg.org/releases/ffmpeg-7.1.1.tar.xz
NVENC headers: https://github.com/FFmpeg/nv-codec-headers

Примечание к сборке: используется `--disable-asm` вместо `--disable-x86asm`,
поскольку без внешнего ассемблера NASM (`x86asm`) остаётся включённым
устаревший inline MMX/MMXEXT-код в `libswscale`, который под GCC 16.2 / MinGW-w64
портит цветовые плоскости при масштабировании видео (зелёные/фиолетовые артефакты).

Сборка:

```sh
./configure --target-os=mingw32 --arch=x86_64 --cc=gcc --cxx=g++ --disable-asm \
  --disable-doc --disable-debug --disable-network --disable-autodetect \
  --disable-everything --enable-ffmpeg --enable-avcodec --enable-avformat \
  --enable-avfilter --enable-swscale --enable-swresample \
  --enable-protocol=file,pipe --enable-demuxer=mov,matroska --enable-muxer=mp4 \
  --enable-decoder=hevc,h264,aac,mp3 --enable-encoder=h264_nvenc,hevc_nvenc,aac,mpeg4 \
  --enable-parser=hevc,h264,aac \
  --enable-filter=scale,fps,format,pad,setsar,concat,amix,volume,adelay,atrim,apad,anullsrc,alimiter,aresample,anull,color,setpts,asetpts,hwdownload,hwupload \
  --enable-bsf=hevc_mp4toannexb,h264_mp4toannexb,aac_adtstoasc \
  --enable-ffnvcodec --enable-nvenc --enable-nvdec \
  --enable-hwaccel=hevc_nvdec,h264_nvdec --extra-cflags=-O2
```

SHA-256: `b145404c349d50bc4336b85d694e064d25b5635b3c32d10ddbd8941d0a427d60`.
