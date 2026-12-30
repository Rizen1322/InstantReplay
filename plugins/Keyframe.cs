// Aura · Keyframe.cs — standalone keyboard and mouse overlay.
// Put this file in Aura's Plugins folder. Only the layout and appearance go to disk.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Aura.PluginSdk;

public sealed class Keyframe : IAuraPlugin
{
    private IAuraContext app = null!;
    private string T(string ru, string en) => app.Language == "en" ? en : ru;
    public string Name => T("Keyframe · Клавиши и мышь", "Keyframe · Keyboard & mouse");
    public string Description => T("Выберите клавиши и настройте подсветку в записи и повторах.",
        "Pick which inputs to highlight in recordings and replays.");

    private sealed record Keycap(int Code, string Label, int Row, int Col, int Units = 1);
    private static readonly List<Keycap> Keyboard = MakeLayout();
    private static readonly int[] MouseCodes = [1, 2, 4, 5, 6];
    private static readonly int[] Reference = [0xC0, 49, 50, 51, 52, 53, 9, 'Q','W','E','R','T',
        'A','S','D','F','G', 0x10, 'Z','X','C','V','B', 0x11, 0x12, 32];

    private static List<Keycap> MakeLayout()
    {
        var list = new List<Keycap>();
        void Row(int row, int start, params (int vk, string text)[] keys)
        {
            foreach (var (vk, text) in keys) list.Add(new(vk, text, row, start++));
        }
        void Letters(int row, string s)
        {
            int col = 1;
            foreach (char ch in s) list.Add(new(ch, ch.ToString(), row, col++));
        }
        Row(0, 0, (27,"ESC"));
        for (int n = 1; n <= 12; n++) list.Add(new(111+n, "F"+n, 0, n));
        Row(1, 0, (192,"~"));
        Letters(1, "1234567890");
        Row(1, 11, (189,"-"),(187,"="),(8,"BKSP"));
        Row(2, 0, (9,"TAB"));
        Letters(2, "QWERTYUIOP");
        Row(2, 11, (219,"["),(221,"]"),(220,"\\"));
        Row(3, 0, (20,"CAPS"));
        Letters(3, "ASDFGHJKL");
        Row(3, 10, (186,";"),(222,"'"),(13,"ENTER"));
        Row(4, 0, (16,"SHIFT"));
        Letters(4, "ZXCVBNM");
        Row(4, 8, (188,","),(190,"."),(191,"/"));
        Row(5, 0, (17,"CTRL"),(91,"WIN"),(18,"ALT"));
        list.Add(new(32, "SPACE", 5, 3, 3));
        Row(1, 14, (45,"INS"),(36,"HOME"),(33,"PG↑"));
        Row(2, 14, (46,"DEL"),(35,"END"),(34,"PG↓"));
        Row(4, 15, (38,"↑"));
        Row(5, 14, (37,"←"),(40,"↓"),(39,"→"));
        Row(1, 17, (144,"NUM"),(111,"N/"),(106,"N*"),(109,"N−"));
        Row(2, 17, (103,"N7"),(104,"N8"),(105,"N9"),(107,"N+"));
        Row(3, 17, (100,"N4"),(101,"N5"),(102,"N6"));
        Row(4, 17, (97,"N1"),(98,"N2"),(99,"N3"));
        Row(5, 17, (96,"N0"),(110,"N."));
        return list;
    }

    private sealed class Options
    {
        public HashSet<int> Keys { get; set; } = new(Reference);
        public HashSet<int> Mouse { get; set; } = new(MouseCodes);
        public bool ShowMouse { get; set; } = true;
        public bool ShowKeys { get; set; } = true;
        public bool Labels { get; set; } = true;
        public bool SpaceLabel { get; set; }
        public string[] Colors { get; set; } = ["07E8EF","080A0F","F4F7FF","FFFFFF","05222C"];
        public int Opacity { get; set; } = 82;
        public int Tilt { get; set; } = 12;
        public int Radius { get; set; } = 5;
        public int Gap { get; set; } = 6;
        public int Border { get; set; } = 2;
        public int Hold { get; set; } = 65;
        public int Font { get; set; } = 0;
    }

    private Options o = new();
    private string FileName => Path.Combine(app.DataDirectory, "keyframe.json");
    private readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private static bool ValidHex(string s) => s is { Length: 6 } && s.All(Uri.IsHexDigit);

    public void Start(IAuraContext aura)
    {
        app = aura;
        try
        {
            if (File.Exists(FileName)) o = JsonSerializer.Deserialize<Options>(File.ReadAllText(FileName)) ?? new();
            o.Keys ??= new(Reference);
            o.Keys.IntersectWith(Keyboard.Select(k => k.Code));
            o.Mouse ??= new(MouseCodes);
            o.Mouse.IntersectWith(MouseCodes);
            if (o.Keys.Count == 0) o.ShowKeys = false;
            if (o.Mouse.Count == 0) o.ShowMouse = false;
            if (!o.ShowKeys && !o.ShowMouse) { o.Keys = new(Reference); o.ShowKeys = true; }
            if (o.Colors is not { Length: 5 } || !o.Colors.All(ValidHex)) o.Colors = new Options().Colors;
            o.Opacity = Math.Clamp(o.Opacity,0,100);
            o.Tilt = Math.Clamp(o.Tilt,0,22);
            o.Radius = Math.Clamp(o.Radius,0,23);
            o.Border = Math.Clamp(o.Border,0,5);
            o.Gap = Math.Clamp(o.Gap,3,14);
            o.Hold = Math.Clamp(o.Hold,0,250);
            o.Font = Math.Clamp(o.Font,0,2);
        }
        catch (Exception ex) { app.Log(ex.Message); o = new(); }
        Rebuild();
        saveTimer.Tick += Save;
    }

    private void Save(object? sender, EventArgs e)
    {
        saveTimer.Stop();
        try
        {
            File.WriteAllText(FileName + ".tmp", JsonSerializer.Serialize(o));
            File.Move(FileName + ".tmp", FileName, true);
        }
        catch (Exception ex) { app.Log(ex.Message); app.Notify(Name, T("Настройки не сохранились", "Could not save settings")); }
    }

    private void Update(bool panel = false)
    {
        Rebuild();
        saveTimer.Stop();
        saveTimer.Start();
        if (panel) BuildPanel();
    }

    public void OnEvent(AuraEvent message)
    {
        if (message is { Kind: EventKind.SettingsChanged, Detail: "language" or "ui" }) BuildPanel();
    }

    public void Dispose()
    {
        saveTimer.Tick -= Save;
        if (saveTimer.IsEnabled) Save(null, EventArgs.Empty);
        parts.Clear();
    }

    // Only the current state of selected buttons is used, without hooks or an input history.
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    private sealed class Part(int code, Drawing idle, Drawing lit)
    {
        public readonly int Code = code;
        public readonly Drawing Idle = idle, Lit = lit;
        public bool Down, Physical;
        public long Until;
    }

    private readonly List<Part> parts = [];
    private int width, height;
    private static SolidColorBrush Ink(string hex, int percent = 100)
    {
        uint v = uint.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var b = new SolidColorBrush(Color.FromArgb((byte)(percent * 255 / 100), (byte)(v >> 16), (byte)(v >> 8), (byte)v));
        b.Freeze();
        return b;
    }

    private void Rebuild()
    {
        parts.Clear();
        var fill = Ink(o.Colors[1], o.Opacity);
        var lit = Ink(o.Colors[0]);
        var outline = o.Border == 0 ? null : new Pen(Ink(o.Colors[2]), o.Border) { LineJoin = PenLineJoin.Round };
        var text = Ink(o.Colors[3]);
        var pressed = Ink(o.Colors[4]);
        var face = new Typeface(new FontFamily(o.Font switch { 1 => "Segoe UI", 2 => "Consolas", _ => "Bahnschrift Condensed, Arial Narrow, Segoe UI" }),
            FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

        void Add(int vk, Geometry geo, Matrix transform, string label = "", double w = 0)
        {
            Drawing Paint(bool active)
            {
                var group = new DrawingGroup();
                using (var dc = group.Open())
                {
                    dc.PushTransform(new MatrixTransform(transform));
                    dc.DrawGeometry(active ? lit : fill, outline, geo);
                    if (label.Length != 0 && o.Labels)
                    {
                        var glyph = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                            face, label.Length == 1 ? 28 : 21, active ? pressed : text, 1);
                        double sx = Math.Min(1, (w - 7) / glyph.Width);
                        dc.PushTransform(new ScaleTransform(sx, 1, w / 2, 24));
                        dc.DrawText(glyph, new Point((w - glyph.Width)/2, (48 - glyph.Height)/2));
                        dc.Pop();
                    }
                    dc.Pop();
                }
                group.Freeze();
                return group;
            }
            var idle = Paint(false);
            parts.Add(new Part(vk, idle, vk == 0 ? idle : Paint(true)));
        }

        // Remove unused rows and columns as a unit so that W stays directly above S.
        var keys = Keyboard.Where(k => o.ShowKeys && o.Keys.Contains(k.Code)).ToArray();
        var rows = keys.Select(k => k.Row).Distinct().Order().ToList();
        var cols = keys.SelectMany(k => Enumerable.Range(k.Col, k.Units)).Distinct().Order().ToList();
        double pitch = 48 + o.Gap;
        double lean = Math.Tan(o.Tilt * Math.PI / 180);
        double keyW = keys.Length == 0 ? 0 : cols.Count * pitch - o.Gap + 48 * lean;
        double keyH = keys.Length == 0 ? 0 : rows.Count * pitch - o.Gap;
        double mouseW = o.ShowMouse ? Math.Clamp(keyH * 0.56, 88, 158) : 0;
        double mouseH = mouseW * 1.5;
        double contentH = Math.Max(keyH, mouseH);
        double mouseX = 5 + keyW + (keyW > 0 && o.ShowMouse ? 24 : 0);
        width = (int)Math.Ceiling(mouseX + mouseW + 5);
        height = (int)Math.Ceiling(contentH + 10);

        foreach (var k in keys)
        {
            double x = 5 + cols.IndexOf(k.Col) * pitch + 48 * lean;
            double y = 5 + rows.IndexOf(k.Row) * pitch + (contentH - keyH) / 2;
            double w = pitch * k.Units - o.Gap;
            Add(k.Code, new RectangleGeometry(new Rect(0,0,w,48), o.Radius, o.Radius),
                new Matrix(1,0,-lean,1,x,y), k.Code == 32 && !o.SpaceLabel ? "" : k.Label, w);
        }
        if (o.ShowMouse)
        {
            double s = mouseW / 144;
            var map = new Matrix(s,0,0,s,mouseX,5+(contentH-mouseH)/2);
            void Mouse(int code, string shape)
            {
                if (code > 0 && !o.Mouse.Contains(code)) return;
                Add(code, Geometry.Parse(shape), map);
            }
            // The body and the five buttons have separate, non-overlapping contours.
            bool side = o.Mouse.Contains(5) || o.Mouse.Contains(6);
            Mouse(0, "M 6,96 L 137,96 Q 144,96 142,104 L 124,204 Q 122,214 113,214 L 31,214 Q 22,214 20,204 " +
                (side ? "L 15,174 L 26,174 Q 33,174 31,166 L 19,104 Q 18,99 13,99 L 5,99 Z" : "L 2,104 Q 0,96 6,96 Z"));
            Mouse(1, "M 2,81 L 19,12 Q 21,2 31,2 L 62,2 Q 69,2 69,9 L 69,34 Q 51,36 51,55 L 51,82 Q 51,89 44,89 L 9,89 Q 0,89 2,81 Z");
            Mouse(2, "M 142,81 L 125,12 Q 123,2 113,2 L 82,2 Q 75,2 75,9 L 75,34 Q 93,36 93,55 L 93,82 Q 93,89 100,89 L 135,89 Q 144,89 142,81 Z");
            Mouse(4, "M 58,54 C 58,35 86,35 86,54 L 86,80 Q 86,89 78,89 L 66,89 Q 58,89 58,80 Z");
            Mouse(6, "M 2,106 L 14,106 L 19,133 L 7,133 Z");
            Mouse(5, "M 8,140 L 20,140 L 25,167 L 13,167 Z");
        }
        // A rebuild publishes an independent layout. Only frozen drawings cross threads.
        var layout = parts.ToArray();
        var initial = new Renderer(layout, width, height, o.Hold).Draw();
        var worker = new Renderer(layout, width, height, o.Hold);
        ((ILiveOverlayContext)app).SetLiveOverlay(initial, worker.Update, Corner.BottomLeft, 28);
    }

    private sealed class Renderer(Part[] layout, int width, int height, int hold)
    {
        private DrawingVisual? scene;
        private RenderTargetBitmap? bitmap;

        public BitmapSource? Update()
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            bool dirty = false;
            foreach (var p in layout)
            {
                if (p.Code == 0) continue;
                bool physical = (GetAsyncKeyState(p.Code) & 0x8000) != 0;
                if (physical && !p.Physical)
                    p.Until = now + hold * System.Diagnostics.Stopwatch.Frequency / 1000;
                p.Physical = physical;
                bool down = physical || now < p.Until;
                if (down == p.Down) continue;
                p.Down = down;
                dirty = true;
            }
            return dirty ? Draw() : null;
        }

        public BitmapSource Draw()
        {
            scene ??= new DrawingVisual();
            using (var dc = scene.RenderOpen())
                foreach (var part in layout) dc.DrawDrawing(part.Down ? part.Lit : part.Idle);
            if (bitmap == null) bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            else bitmap.Clear();
            bitmap.Render(scene);
            return bitmap;
        }
    }

    private readonly StackPanel root = new();
    private int tab, bank, channel;

    public FrameworkElement CreatePanel()
    {
        BuildPanel();
        return root;
    }

    private static Button ButtonFor(string label, Action click, bool selected = false)
    {
        var b = PluginUi.Button(label, click);
        b.Margin = new Thickness(0,0,6,6);
        b.Padding = new Thickness(11,0,11,0);
        b.Height = 30;
        if (selected)
        {
            b.SetResourceReference(Control.BackgroundProperty, "AccentSoftBrush");
            b.SetResourceReference(Control.BorderBrushProperty, "AccentBrush");
            b.SetResourceReference(Control.ForegroundProperty, "TxBrush");
            b.FontWeight = FontWeights.SemiBold;
        }
        return b;
    }

    private static WrapPanel Line(params FrameworkElement[] controls)
    {
        var row = new WrapPanel();
        foreach (var item in controls) row.Children.Add(item);
        return row;
    }

    private void BuildPanel()
    {
        root.Children.Clear();
        var titles = new[] { T("Клавиши","Keys"), T("Оформление","Design"), T("Цвета","Colors") };
        var tabs = Line();
        foreach (int i in Enumerable.Range(0, titles.Length))
            tabs.Children.Add(ButtonFor(titles[i], () => { tab = i; BuildPanel(); }, tab == i));
        tabs.Margin = new Thickness(0,2,0,8);
        root.Children.Add(tabs);
        if (tab == 0) KeysPanel();
        else if (tab == 1) DesignPanel();
        else ColorsPanel();
    }

    private void KeysPanel()
    {
        void Layout(params int[] codes)
        {
            o.Keys = new(codes);
            o.ShowKeys = true;
            bank = codes.Contains(38) ? 1 : 0;
            Update(true);
        }

        root.Children.Add(Line(
            ButtonFor(T("Игровая","Gaming"), () => Layout(Reference), o.ShowKeys && o.Keys.SetEquals(Reference)),
            ButtonFor("WASD", () => Layout('W','A','S','D'), o.ShowKeys && o.Keys.SetEquals(['W','A','S','D'])),
            ButtonFor("WASD +", () => Layout('W','A','S','D',16,17,32), o.ShowKeys && o.Keys.SetEquals(['W','A','S','D',16,17,32])),
            ButtonFor(T("Стрелки","Arrows"), () => Layout(37,38,39,40), o.ShowKeys && o.Keys.SetEquals([37,38,39,40])),
            ButtonFor(T("Очистить","Clear"), () => { o.Keys.Clear(); o.ShowKeys = false; EnsureVisible(); Update(true); })));

        var picker = new StackPanel();
        var top = Line(
            ButtonFor(T("Клавиатура","Keyboard") + "  ·  " + o.Keys.Count, () =>
            {
                o.ShowKeys = !o.ShowKeys;
                if (o.Keys.Count == 0) o.Keys = new(Reference);
                EnsureVisible();
                Update(true);
            }, o.ShowKeys),
            ButtonFor(T("Основные","Main keys"), () => { bank = 0; BuildPanel(); }, bank == 0),
            ButtonFor(T("Навигация и Num","Navigation & Num"), () => { bank = 1; BuildPanel(); }, bank == 1));
        picker.Children.Add(top);
        var board = new Canvas { Width = bank == 0 ? 14 * 45 : 7 * 45, Height = (bank == 0 ? 6 : 5) * 36 };
        foreach (var k in Keyboard.Where(k => (k.Col < 14) == (bank == 0)))
        {
            var key = ButtonFor(k.Label, () =>
            {
                if (!o.ShowKeys) o.Keys.Clear();
                if (!o.Keys.Remove(k.Code)) o.Keys.Add(k.Code);
                o.ShowKeys = o.Keys.Count > 0;
                EnsureVisible();
                Update(true);
            }, o.ShowKeys && o.Keys.Contains(k.Code));
            key.Width = 45*k.Units - 4;
            key.Height = 32;
            key.Padding = new Thickness(0);
            key.Margin = new Thickness(0);
            key.FontSize = k.Label.Length > 3 ? 10 : 12;
            key.FontWeight = FontWeights.SemiBold;
            key.Tag = k.Code;
            Canvas.SetLeft(key, (k.Col - (bank == 0 ? 0 : 14))*45);
            Canvas.SetTop(key, (k.Row - bank)*36);
            board.Children.Add(key);
        }
        picker.Children.Add(new Viewbox { Child = board, StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,4,0,6) });
        picker.Children.Add(PluginUi.Text(T("Нажмите на клавишу, чтобы показать или скрыть её. Зелёным отмечены выбранные.",
            "Click a key to show or hide it. Selected keys are green."), true));
        root.Children.Add(PluginUi.Card(picker));

        string[] labels = [T("ЛКМ","Left"), T("ПКМ","Right"), T("Колесо","Middle"), T("Назад","Back"), T("Вперёд","Forward")];
        var mouse = Line(ButtonFor(T("Мышь","Mouse") + "  ·  " + o.Mouse.Count, () =>
        {
            o.ShowMouse = !o.ShowMouse;
            if (o.Mouse.Count == 0) o.Mouse = new(MouseCodes);
            EnsureVisible();
            Update(true);
        }, o.ShowMouse));
        mouse.Margin = new Thickness(0,12,0,0);
        foreach (int i in Enumerable.Range(0, MouseCodes.Length))
        {
            int vk = MouseCodes[i];
            mouse.Children.Add(ButtonFor(labels[i], () =>
            {
                if (!o.ShowMouse) o.Mouse.Clear();
                if (!o.Mouse.Remove(vk)) o.Mouse.Add(vk);
                o.ShowMouse = o.Mouse.Count > 0;
                EnsureVisible();
                Update(true);
            }, o.ShowMouse && o.Mouse.Contains(vk)));
        }
        root.Children.Add(mouse);
    }

    private void EnsureVisible()
    {
        if (o.ShowKeys || o.ShowMouse) return;
        if (o.Keys.Count > 0) o.ShowKeys = true;
        else
        {
            if (o.Mouse.Count == 0) o.Mouse = new(MouseCodes);
            o.ShowMouse = true;
        }
    }

    private static FrameworkElement Range(string label, int value, int min, int max, string unit, Action<int> set)
    {
        var row = new DockPanel { Margin = new Thickness(0,5,0,5) };
        var name = PluginUi.Text(label);
        name.VerticalAlignment = VerticalAlignment.Center;
        name.Width = 142;
        row.Children.Add(name);
        var amount = PluginUi.Text(value + unit);
        amount.TextAlignment = TextAlignment.Right;
        amount.Width = 68;
        amount.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(amount, Dock.Right);
        row.Children.Add(amount);
        var slider = new Slider { Minimum = min, Maximum = max, Value = value, Width = double.NaN,
            IsSnapToTickEnabled = true, TickFrequency = 1, SmallChange = 1, HorizontalAlignment = HorizontalAlignment.Stretch };
        slider.ValueChanged += (_,_) => { int n = (int)Math.Round(slider.Value); amount.Text = n + unit; set(n); };
        row.Children.Add(slider);
        return row;
    }

    private void DesignPanel()
    {
        void Preset(int tilt, int round, int gap, int border, int font, int alpha)
        {
            o.Tilt = tilt; o.Radius = round; o.Gap = gap; o.Border = border; o.Font = font; o.Opacity = alpha;
            Update(true);
        }
        root.Children.Add(Line(
            ButtonFor(T("Классика","Classic"), () => Preset(12,5,6,2,0,82)),
            ButtonFor(T("Мягкие","Soft"), () => Preset(0,14,7,1,1,86)),
            ButtonFor(T("Контур","Outline"), () => Preset(0,6,6,2,2,0)),
            ButtonFor(T("Аркада","Arcade"), () => Preset(18,1,7,3,2,92))));
        root.Children.Add(PluginUi.Card(
            Range(T("Наклон","Tilt"),o.Tilt,0,22,"°",v => {o.Tilt=v; Update();}),
            Range(T("Скругление","Corners"),o.Radius,0,23," px",v => {o.Radius=v; Update();}),
            Range(T("Промежуток","Gap"),o.Gap,3,14," px",v => {o.Gap=v; Update();}),
            Range(T("Обводка","Outline"),o.Border,0,5," px",v => {o.Border=v; Update();}),
            Range(T("Плотность фона","Fill opacity"),o.Opacity,0,100,"%",v => {o.Opacity=v; Update();}),
            Range(T("Мин. подсветка","Min. highlight"),o.Hold,0,250,T(" мс"," ms"),v => {o.Hold=v; Update();})));
        var fonts = Line(ButtonFor(T("Подписи","Labels"), () => { o.Labels = !o.Labels; Update(true); }, o.Labels),
            ButtonFor("SPACE", () => { o.SpaceLabel = !o.SpaceLabel; Update(true); }, o.SpaceLabel));
        fonts.Margin = new Thickness(0,12,0,0);
        string[] names = [T("Узкий","Narrow"),"Segoe UI","Consolas"];
        foreach (int i in Enumerable.Range(0,3))
            fonts.Children.Add(ButtonFor(names[i], () => { o.Font = i; Update(true); }, o.Font == i));
        root.Children.Add(fonts);
    }

    private static Border Swatch(string hex, int size) => new()
    {
        Background = Ink(hex), Width = size, Height = size, CornerRadius = new CornerRadius(size * .28),
        BorderBrush = Ink("9CA6B7", 45), BorderThickness = new Thickness(1)
    };

    private void ColorsPanel()
    {
        var themes = Line();
        void Theme(string title, params string[] colors)
        {
            var b = ButtonFor(title, () => { o.Colors = (string[])colors.Clone(); Update(true); });
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(Swatch(colors[0],14));
            var text = PluginUi.Text(title);
            text.Margin = new Thickness(7,0,0,0);
            row.Children.Add(text);
            b.Content = row;
            themes.Children.Add(b);
        }
        Theme(T("Лёд","Ice"), new Options().Colors);
        Theme(T("Лайм","Lime"),"C4FF52","0F1512","CDDABE","EDF5EB","172312");
        Theme(T("Сакура","Sakura"),"FF86B5","270F22","FDB6D9","FFF2F8","381028");
        Theme(T("Ультра","Ultra"),"9866FF","15102B","AC9EFF","F5F5FF","FFFFFF");
        Theme(T("Свет","Light"),"2261F6","FFFFFF","CAD5EA","152339","FFFFFF");
        root.Children.Add(themes);
        string[] fields = [T("Нажатие","Pressed"),T("Фон","Fill"),T("Обводка","Outline"),T("Текст","Text"),T("Текст нажатия","Active text")];
        var fieldsRow = Line();
        Border sample = null!;
        foreach (int i in Enumerable.Range(0, fields.Length))
        {
            var b = ButtonFor(fields[i], () => { channel = i; BuildPanel(); }, channel == i);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var dot = Swatch(o.Colors[i],14);
            if (channel == i) sample = dot;
            row.Children.Add(dot);
            var label = PluginUi.Text(fields[i]);
            label.Margin = new Thickness(6,0,0,0);
            row.Children.Add(label);
            b.Content = row;
            fieldsRow.Children.Add(b);
        }
        // This comparison is local to the panel. It never simulates input in a recording.
        var normal = new Image { Width = 62, Height = 50 };
        var active = new Image { Width = 62, Height = 50 };
        void Compare()
        {
            var key = parts.FirstOrDefault(p => p.Code == 'W') ?? parts.First(p => p.Code != 0);
            normal.Source = new DrawingImage(key.Idle);
            active.Source = new DrawingImage(key.Lit);
        }
        Compare();
        TextBlock Legend(string caption)
        {
            var label = PluginUi.Text(caption, true);
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new Thickness(8,0,24,0);
            return label;
        }
        var comparison = Line(normal, Legend(T("Обычный вид","Idle")), active, Legend(T("При нажатии","Pressed")));
        var preview = Swatch(o.Colors[channel],32);
        var input = new TextBox { Text = "#"+o.Colors[channel], Width = 120, MaxLength = 7,
            Padding = new Thickness(5,0,5,0), CharacterCasing = CharacterCasing.Upper, Margin = new Thickness(10,0,0,0),
            VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center };
        var hint = PluginUi.Text(T("Цвет в формате #RRGGBB","Hex color #RRGGBB"),true);
        hint.VerticalAlignment = VerticalAlignment.Center;
        hint.Margin = new Thickness(12,0,0,0);
        var channels = new StackPanel();
        void SetColor(string hex)
        {
            o.Colors[channel] = hex;
            preview.Background = sample.Background = Ink(hex);
            Update();
            Compare();
        }
        bool syncing = false;
        void SyncSliders()
        {
            channels.Children.Clear();
            string[] rgb = [T("Красный","Red"),T("Зелёный","Green"),T("Синий","Blue")];
            byte[] bytes = Convert.FromHexString(o.Colors[channel]);
            foreach (int i in Enumerable.Range(0,3))
                channels.Children.Add(Range(rgb[i],bytes[i],0,255,"",v =>
                {
                    bytes[i] = (byte)v;
                    string hex = Convert.ToHexString(bytes);
                    syncing = true;
                    input.Text = "#" + hex;
                    syncing = false;
                    SetColor(hex);
                }));
        }
        SyncSliders();
        input.TextChanged += (_,_) =>
        {
            if (syncing) return;
            var hex = input.Text.TrimStart('#');
            if (!ValidHex(hex)) return;
            SetColor(hex);
            SyncSliders();
        };
        input.LostKeyboardFocus += (_,_) => input.Text = "#" + o.Colors[channel];
        input.GotKeyboardFocus += (_,_) => input.SelectAll();
        root.Children.Add(PluginUi.Card(comparison,fieldsRow,Line(preview,input,hint),channels));
    }
}
