# Проверка окна оверлея Aura

Команда `dotnet run --project tests/OverlayCheck -c Release -p:Platform=x64` показывает отдельное диагностическое окно. Нужна интерактивная сессия Windows x64. Утилита запускается с правами текущего пользователя. Она использует настоящий `PluginScreenWindow` из Aura и синтетическое изображение. Настройки не загружаются, плагины и службы записи не запускаются.

Должно быть видно одно зелёное кольцо без чёрного фона. Нажмите мышью на кнопку в центре. Если появляется «Нажатие прошло», клик дошёл до нижнего окна. При нескольких мониторах перетащите окно на каждый из них целиком.

* `WPF` означает, что основной способ вывода доступен.
* `WPF Win32=8 → DWM` означает, что Windows отклонила первый вызов исключения из захвата. Aura создала новое окно с системным управлением прозрачностью.
* `GetWindowDisplayAffinity = 0x11` подтверждает установку флага. В этом тесте нет захвата дисплея. Видимость картинки и отсутствие чёрного прямоугольника проверяются глазами.

В Windows 10 несовместимость прозрачного окна WPF с исключением из захвата может давать код 8. См. [разбор Microsoft](https://github.com/microsoft/Windows.UI.Composition-Win32-Samples/issues/56), [проверку на сборке 19045](https://github.com/ph1-st/game-translation-hud/issues/1) и [документацию GetWindowDisplayAffinity](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getwindowdisplayaffinity).

## Автоматизированный запуск

```powershell
$preview = Join-Path ([IO.Path]::GetTempPath()) ("overlay-" + [guid]::NewGuid().ToString("N") + ".png")
dotnet run --project tests/OverlayCheck -c Release -p:Platform=x64 -- --check "$preview"
if ($LASTEXITCODE -or !(Test-Path -LiteralPath $preview)) { throw "Overlay check failed" }
dotnet run --project tests/Plugins.SelfCheck -c Release -p:Platform=x64 -- --screen
if ($LASTEXITCODE) { throw "Overlay lifecycle failed" }
```

Первый запуск создаёт настоящее окно с прозрачным содержимым, скрывает его и показывает снова. Изображение PNG собирается в памяти из элементов тестовой панели и кольца для проверки вёрстки. Это не снимок рабочего стола и не подтверждение фактического смешивания DWM. Второй запуск проверяет повторную попытку с имитацией ошибки 8, настоящий флаг исключения, масштабирование, закрытие окон и неизменность пикселей слоя видео.
