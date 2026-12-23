# Проверка перемотки на экране Windows

Запуск из корня проекта в PowerShell. Нужны интерактивный рабочий стол Windows с цветом 32 бита, .NET 10 и Python с пакетами numpy, opencv-python и imageio-ffmpeg. Тест открывает видимое окно редактора без звука и сохраняет только область с номером кадра и кодом. Во время прогона оставьте окно на месте.

```powershell
dotnet build src/Aura/Aura.csproj -c Release
$run = Join-Path $env:TEMP ("aura-frames-" + [guid]::NewGuid())
python tests/EditorResume/make_clip.py "$run.mp4"
python tests/EditorResume/capture.py $run "$run.mp4"
python tests/EditorResume/report.py $run
```

В тестовом MP4 каждый кадр пронумерован. Две дорожки с сигналами 440 и 880 Гц включают режим «Вместе». Для проверки HEVC Main 10 на машине с NVENC можно перед захватом перекодировать тестовый файл и указать его в capture.py. Для каждого запуска используйте новый каталог.

```powershell
$ff = python -c "import imageio_ffmpeg as f; print(f.get_ffmpeg_exe())"
& $ff -n -i "$run.mp4" -map 0:v -map 0:a -vf "scale=2560:1440,format=p010le" -c:v hevc_nvenc -g 120 -bf 3 -c:a copy "$run-hevc.mp4"
python tests/EditorResume/capture.py "$run-hevc" "$run-hevc.mp4"
python tests/EditorResume/report.py "$run-hevc"
```

Редактор вызывает те же обработчики шага и воспроизведения, что и клавиши со стрелками и пробел. Серии из 8 и 15 шагов идут подряд, по 3 шага — с интервалом 450 мс. В actions.csv записаны действия, выбранное время и время LibVLC. Первая строка показывает идентификатор сведённой и активной дорожек. В frames.csv записаны изменения изображения, прочитанные с рабочего стола через BitBlt. Код −1 означает, что на экране не нашлось маркера.

Проверка сопоставляет кадр перед Play и движение видео в следующие 900 мс. Она учитывает пропуски при захвате экрана. Если видео пошло от старой позиции, вернулось к предыдущему ключевому кадру или застыло, report.py завершится с ошибкой. Для разбора рядом сохраняются JPG с именами «время-номер».
