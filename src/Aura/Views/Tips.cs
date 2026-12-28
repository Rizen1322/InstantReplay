using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Aura.Core.Settings;

namespace Aura.Views;

/// <summary>
/// Советы в боковой панели разделов. Каждый заход в раздел показывает следующий
/// совет, а не один и тот же: постоянную надпись глаз перестаёт замечать на второй
/// день. Советы только про то, что в Aura действительно есть, а сочетания клавиш
/// берутся из настроек, чтобы после переназначения совет не врал.
/// </summary>
public static class Tips
{
    private static readonly Random Rng = new();
    private static readonly Dictionary<string, int> Cursor = [];

    private static IReadOnlyList<string> Pool(string topic) =>
        // Совет про сочетание, которое не назначено, звучал бы как « сохраняет…»
        Raw(topic).Where(tip => !tip.StartsWith(' ') && !tip.Contains(",  ") && !tip.Contains(" , ")).ToList();

    private static IReadOnlyList<string> Raw(string topic)
    {
        var s = Services.Settings.Current;
        return topic switch
        {
            "video" =>
            [
                Loc.Text("HEVC весит примерно вдвое меньше H.264 при той же картинке. H.264 нужен, только если ролик пойдёт туда, где HEVC не открывается.", "HEVC files are about half the size of H.264 at similar quality. Choose H.264 when you need wider playback support."),
                Loc.Text("Если игра выдаёт кадров намного больше, чем показывает монитор, ограничь FPS в игре чуть ниже частоты экрана. Видеокарта освободится, и запись станет ровнее.", "If the game runs faster than your display, cap its FPS just below the refresh rate. This leaves GPU capacity for smoother recording."),
                Loc.Text("120 и 144 кадра нужны для замедленного просмотра. Файл и нагрузка на видеокарту растут почти вдвое.", "120 and 144 FPS are useful for slow motion. File size and GPU load can nearly double."),
                Loc.Text("Десять бит убирают ступеньки на градиентах неба и дыма, а места почти не добавляют.", "10-bit video smooths out color bands in skies and smoke with little impact on file size."),
                Loc.Text("Запись 1440p на мониторе 4K уменьшается на видеокарте и почти не нагружает процессор.", "When recording at 1440p on a 4K monitor, the GPU scales the image with very little CPU usage."),
                Loc.Text("Курсор в записи нужен для гайдов и стратегий. В шутерах он только мешает.", "Include the cursor for tutorials and strategy games. Hide it in shooters."),
            ],
            "audio" =>
            [
                Loc.Text("Раздельные дорожки пишут игру и микрофон отдельно. В редакторе потом можно оставить только игру.", "Record the game and microphone on separate tracks to keep only the game audio in the editor."),
                Loc.Text("Порог микрофона глушит всё, что тише отметки на шкале. Поставь его чуть выше шума в тишине, и клавиатура пропадёт между фразами.", "The mic threshold mutes sounds below the marker. Set it just above room noise to hide keyboard taps between phrases."),
                Loc.Text("Шумодав убирает вентилятор и клавиатуру, но немного нагружает процессор. С хорошим микрофоном в тихой комнате его можно выключить.", "Noise suppression reduces fan and keyboard noise but uses some CPU. Try switching it off in a quiet room with a good mic."),
                Loc.Text("Если голос тонет в игре, убавь игру до 70-80%, а не поднимай микрофон выше 100%: так звук не начнёт хрипеть.", "If your voice gets lost in the game audio, lower the game to 70–80% to avoid clipping from boosting your mic above 100%."),
                Loc.Text("Шкалы справа показывают, что попадёт в запись прямо сейчас. Жёлтая и красная зоны значат, что звук скоро начнёт хрипеть.", "Meters on the right show current recording levels. Yellow and red warn of possible distortion."),
            ],
            "keys" =>
            [
                (Loc.English ? $"{s.HotkeySaveLast30} saves just the last 30 seconds. No need to trim a full replay for a single moment." : $"{s.HotkeySaveLast30} сохраняет только последние 30 секунд: не придётся резать трёхминутный повтор ради одного момента."),
                Loc.Text("Боковые кнопки мыши удобны для сохранения: их не надо искать на клавиатуре посреди боя.", "Use a side mouse button to save without searching for a key mid-fight."),
                Loc.Text("Если сочетание держит другая программа, нажатие может уйти ей. Такие сочетания видно в проверке справа.", "If another app uses the same shortcut, it might intercept it. Check for conflicts on the right."),
                (Loc.English ? $"{s.HotkeyScreenshotRegion} opens region capture. Hold Ctrl to snap the selection to windows and panels." : $"{s.HotkeyScreenshotRegion} открывает скриншот области. С зажатым Ctrl рамка сама прилипает к окнам и панелям."),
                (Loc.English ? $"{s.HotkeyOpenFolder} opens the recordings folder from any game." : $"{s.HotkeyOpenFolder} открывает папку с записями из любой игры."),
                Loc.Text("Сочетания работают и в полноэкранной игре: Aura слушает клавиатуру на уровне системы, фокус ей не нужен.", "Shortcuts work in full-screen games as well. Aura handles keyboard events globally."),
            ],
            "files" =>
            [
                Loc.Text("Правый клик по клипу, «Сжать для Discord»: ролик ужмётся под лимит из этого раздела.", "Right-click a clip and choose Compress for Discord to fit the limit set here."),
                Loc.Text("Папку записей лучше держать на SSD. Повтор на три минуты весит сотни мегабайт и должен лечь на диск за пару секунд.", "Keep recordings on an SSD. A three-minute replay can be hundreds of megabytes and needs to save in seconds."),
                Loc.Text("Недописанные файлы от прерванных сохранений Aura удаляет сама при следующем запуске.", "Aura removes incomplete files from interrupted saves on the next launch."),
                Loc.Text("Клипы лежат по папкам с именем игры, поэтому их легко найти и в проводнике.", "Aura groups clips in folders by game so you can easily find them in File Explorer."),
                Loc.Text("Кэш превью можно очистить в разделе «Приложение»: кадры карточек соберутся заново.", "Clear the preview cache under App to rebuild clip thumbnails."),
            ],
            "app" =>
            [
                Loc.Text("Уведомление не забирает фокус у игры: клавиши и мышь продолжают работать, пока оно на экране.", "Notifications let you keep playing with your keyboard and mouse while they are on screen."),
                Loc.Text("Свой звук сохранения: любой WAV. Короткий, до полсекунды, звучит приятнее всего.", "Choose any WAV file for the save sound. Short clips under half a second work well."),
                Loc.Text("Со стартом в трее окно не выскакивает при входе в Windows, а повтор включается сам.", "Start in the tray to enable replay at sign-in while keeping the main window hidden."),
                Loc.Text("Если уведомления перекрывают миникарту или чат, перенеси их в другой угол на схеме выше.", "If notifications cover chat or the minimap, move them to another corner using the diagram above."),
            ],
            _ =>
            [
                (Loc.English ? $"{s.HotkeySaveReplay} saves the entire replay buffer. {s.HotkeySaveLast30} saves only the last 30 seconds." : $"{s.HotkeySaveReplay} сохраняет весь буфер повтора, {s.HotkeySaveLast30} только последние 30 секунд."),
                Loc.Text("Потяни по ленте буфера, чтобы сохранить только последние секунды, а не весь повтор.", "Drag along the buffer timeline to save just the last few seconds."),
                Loc.Text("В редакторе клипа I и O ставят начало и конец, Ctrl+E сохраняет фрагмент без перекодирования.", "In the editor, press I and O to mark the start and end. Ctrl+E saves without re-encoding."),
                Loc.Text("Скриншот области можно разметить стрелками и текстом прямо поверх экрана, до сохранения.", "Draw arrows and add text directly on a captured region before saving it."),
                Loc.Text("Если запись дёргается в тяжёлой игре, загляни в раздел «Система»: там видно, успевает ли видеокарта.", "For stuttering recordings, check System to see if the GPU can keep up."),
            ]
        };
    }

    /// <summary>Следующий совет раздела. Порядок перемешан, но подряд не повторяется.</summary>
    public static string Next(string topic)
    {
        var pool = Pool(topic);
        int index;
        lock (Cursor)
        {
            if (!Cursor.TryGetValue(topic, out int last)) last = Rng.Next(pool.Count);
            index = (last + 1 + Rng.Next(Math.Max(1, pool.Count - 1))) % pool.Count;
            if (index == last) index = (index + 1) % pool.Count;
            Cursor[topic] = index;
        }
        return pool[index];
    }

    /// <summary>
    /// Панель «Совет» для правой колонки: заголовок, текст и кнопка «Ещё». Совет
    /// меняется при каждом показе раздела.
    /// </summary>
    public static Border Panel(string topic, out Action refresh)
    {
        var text = new TextBlock { Style = (Style)Application.Current.FindResource("AsideNote") };
        var more = new Button
        {
            Style = (Style)Application.Current.FindResource("BtnPlain"),
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            Margin = new Thickness(0, 0, -8, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11.5,
            FontWeight = FontWeights.Normal
        };
        more.SetResourceReference(Control.ForegroundProperty, "Tx2Brush");
        var head = new Grid { Margin = new Thickness(0, -4, 0, 6) };
        var title = new TextBlock
        {
            Style = (Style)Application.Current.FindResource("AsideTitle"),
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        head.Children.Add(title);
        head.Children.Add(more);

        var body = new StackPanel();
        body.Children.Add(head);
        body.Children.Add(text);

        refresh = () =>
        {
            title.Text = Loc.Text("Совет", "Tip");
            more.Content = Loc.Text("Ещё совет", "Next tip");
            text.Text = Next(topic);
        };
        var show = refresh;
        more.Click += (_, _) => show();
        refresh();
        return new Border { Style = (Style)Application.Current.FindResource("AsidePanel"), Child = body };
    }
}
