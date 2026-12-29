namespace Aura.Core.Saving.Mp4;

/// <summary>
/// Фрагментированный MP4 для обычной записи в файл: оглавление в начале описывает
/// только дорожки, а кадры идут фрагментами (moof + mdat) по мере записи.
///
/// ЗАЧЕМ ФРАГМЕНТЫ. Запись может идти часами, и если процесс упадёт или пропадёт
/// питание, обычный MP4 без финального moov не откроется вовсе. Здесь можно
/// прочитать файл от начала до последнего целого фрагмента даже при длинном GOP.
///
/// ЗАЧЕМ СВОЙ. Писатель Media Foundation адресует данные 32-битными смещениями,
/// поэтому запись приходилось резать на части по 3.5 ГБ. Во фрагментах смещения
/// отсчитываются от начала своего moof, поэтому файл может превышать 4 ГБ.
///
/// Не потокобезопасен: все вызовы — из одного потока писателя.
/// </summary>
public sealed class FragmentedMp4Writer : IDisposable
{
    /// <summary>Фрагмент закрывается на ключевом кадре, когда накопилось не меньше этого.</summary>
    private const long FragmentTicks = 20_000_000; // 2 с
    private const long MaxFragmentTicks = 2 * FragmentTicks;
    private const int MaxVideoPayload = 128 << 20;
    // Разрешаем обгон для B-кадров и краткой задержки видеокодера. Если видео
    // не вернулось, заканчиваем часть на последнем кадре, без растяжения картинки.
    internal const long MaxAudioLeadTicks = 2 * TimeSpan.TicksPerSecond;
    internal const int MaxAudioPayloadPerTrack = 1 << 20;
    private const int MaxPendingAudioSamples = 1024;
    private long _latestVideoPts;
    public bool VideoStalled { get; private set; }

    internal long BufferedBytes
    {
        get
        {
            long bytes = _videoPending.Data.Capacity + _scratch.LongLength;
            foreach (var pending in _audioPending) bytes += pending.Data.Capacity;
            return bytes;
        }
    }

    private sealed class Pending
    {
        public readonly List<(int Size, long Dts, int Cts, bool Key)> Samples = [];
        public readonly MemoryStream Data = new();
        public long FirstDts = -1;
    }

    private readonly Stream _out;
    private readonly Mp4VideoFormat _video;
    private readonly IReadOnlyList<Mp4AudioFormat> _audio;
    private readonly Pending _videoPending = new();
    private readonly Pending[] _audioPending;
    private readonly long[] _audioNextDts;   // в сэмплах 48 кГц
    private readonly List<(long Time, long MoofOffset)> _randomAccess = [];
    private uint _sequence;
    private long _mehdOffset;
    private long _lastVideoDts;
    private bool _hasVideo;   // время декодирования с B-кадрами бывает отрицательным — это не признак
    private long _videoEnd;
    private byte[] _scratch = new byte[1 << 20];
    private bool _finished;

    /// <summary>
    /// Всё о записанных сэмплах, чтобы в конце дописать обычное оглавление. Vegas
    /// (и часть старых редакторов) фрагментированный MP4 не открывает вовсе, а
    /// DaVinci, Premiere и плееры открывают. Поэтому при закрытии файла он
    /// превращается в обычный: кусок на дорожку в каждом фрагменте, данные остаются
    /// на месте, переписывается лишь несколько байт и дописывается moov в конец.
    /// </summary>
    private Mp4Defragment.TrackIndex? _videoIndex = new();
    private readonly int _maxMoovBytes;
    private long _fixedHeaderBytes;
    private Mp4Defragment.TrackIndex[] _audioIndex = [];
    private long _headerMoovOffset = -1;

    /// <summary>Заглушка «free» на 16 байт сразу за ftyp (см. Mp4Defragment.Finalize).</summary>
    private long _placeholderOffset = -1;
    private long _mfraOffset = -1;

    public FragmentedMp4Writer(Stream output, Mp4VideoFormat video, IReadOnlyList<Mp4AudioFormat> audio)
        : this(output, video, audio, Mp4Keyframes.MaxMoovBytes) { }

    internal FragmentedMp4Writer(Stream output, Mp4VideoFormat video, IReadOnlyList<Mp4AudioFormat> audio, int maxMoovBytes)
    {
        _maxMoovBytes = maxMoovBytes;
        _out = output;
        _video = video;
        _audio = audio;
        _audioPending = new Pending[audio.Count];
        _audioNextDts = new long[audio.Count];
        for (int i = 0; i < audio.Count; i++) { _audioPending[i] = new Pending(); _audioNextDts[i] = -1; }
        _audioIndex = new Mp4Defragment.TrackIndex[audio.Count];
        for (int i = 0; i < audio.Count; i++) _audioIndex[i] = new Mp4Defragment.TrackIndex(recordVideoTables: false);
    }

    private bool _headerWritten;

    /// <summary>Запись фрагмента сорвалась: дальше в файл ничего не пишем.</summary>
    private bool _broken;

    /// <summary>Конец последнего целиком записанного фрагмента (или заголовка).</summary>
    private long _lastGoodEnd;

    /// <summary>Сколько байт уже в файле.</summary>
    public long BytesWritten => _out.Position;

    /// <summary>Хотя бы один видеофрагмент целиком записан и сброшен в поток.</summary>
    internal bool HasCompleteVideoFragment { get; private set; }

    /// <summary>Длительность записанного видео, 100-нс тики.</summary>
    public long DurationTicks => _videoEnd * 10_000_000 / _video.Timescale;

    /// <summary>
    /// Сдвиг показа первого кадра относительно декодирования (B-кадры): первый кадр
    /// показывается позже, чем декодируется. В edts показ начинается с него — как
    /// делает сам ffmpeg во фрагментированных файлах. Отрицательные сдвиги в trun
    /// пробовали: ffmpeg и плееры на нём тогда сдвигают картинку на кадр вперёд
    /// относительно звука.
    /// </summary>
    private int _ctsShift;

    /// <summary>Заголовок пишется на первом кадре: к нему уже известен сдвиг показа.</summary>
    private void WriteHeader(int firstCts)
    {
        _headerWritten = true;
        _ctsShift = firstCts;   // для диагностики: сдвиг ушёл в edts
        var w = new BoxWriter();
        Mp4Boxes.Ftyp(w, fragmented: true, _video.Codec);

        // Гибридный MP4, как у OBS: место под заголовок одного большого mdat.
        // Пока запись идёт, это просто пустой блок, и файл остаётся обычным
        // фрагментированным MP4, который переживает падение. При закрытии заглушка
        // становится mdat на весь файл до нового оглавления в конце.
        _placeholderOffset = _out.Position + w.Length;
        w.U32(16);
        w.Bytes("free"u8);
        w.U64(0);

        _headerMoovOffset = _out.Position + w.Length;
        w.Begin("moov");
        Mp4Boxes.Mvhd(w, 0, _audio.Count + 2);
        WriteEmptyTrak(w, 1, audio: false, null, firstCts);
        for (int i = 0; i < _audio.Count; i++) WriteEmptyTrak(w, i + 2, audio: true, _audio[i], 0);

        w.Begin("mvex");
        // Общая длительность; проставляется при закрытии файла. Пока запись идёт,
        // плееры узнают её сами, обходя фрагменты.
        w.BeginFull("mehd", 1, 0);
        _mehdOffset = w.Length;
        w.U64(0);
        w.End();
        for (int id = 1; id <= _audio.Count + 1; id++)
        {
            w.BeginFull("trex", 0, 0);
            w.U32((uint)id);
            w.U32(1);   // sample description index
            w.U32(0); w.U32(0); w.U32(0);
            w.End();
        }
        w.End(); // mvex
        w.End(); // moov

        // В начальной шапке уже есть описания дорожек и пустые таблицы.
        // В конечной могут добавиться edts с двумя правками (64 байта)
        // и заголовки ctts и stss (по 16 байт) на дорожку.
        _fixedHeaderBytes = w.Length + 96L * (1 + _audio.Count);

        // Заголовок пишется с начала файла, поэтому смещение mehd в буфере и в файле совпадает.
        _out.Write(w.Span);
        _out.Flush();
        _lastGoodEnd = _out.Position;
    }

    private void WriteEmptyTrak(BoxWriter w, int trackId, bool audio, Mp4AudioFormat? format, int mediaStart)
    {
        w.Begin("trak");
        Mp4Boxes.Tkhd(w, trackId, 0, audio, audio ? 0 : _video.Width, audio ? 0 : _video.Height);
        Mp4Boxes.Edts(w, 0, 0, mediaStart);
        w.Begin("mdia");
        Mp4Boxes.Mdhd(w, audio ? format!.SampleRate : _video.Timescale, 0);
        Mp4Boxes.Hdlr(w, audio, audio ? format!.Name : "Video");
        w.Begin("minf");
        Mp4Boxes.MediaHeaderAndDinf(w, audio);
        w.Begin("stbl");
        w.BeginFull("stsd", 0, 0);
        w.U32(1);
        if (audio) format!.WriteSampleEntry(w); else _video.WriteSampleEntry(w);
        w.End();
        foreach (string box in new[] { "stts", "stsc", "stco" })
        {
            w.BeginFull(box, 0, 0);
            w.U32(0);
            w.End();
        }
        w.BeginFull("stsz", 0, 0);
        w.U32(0); w.U32(0);
        w.End();
        w.End(); w.End(); w.End(); w.End();
    }

    /// <summary>Кадр видео в Annex B. Время — 100-нс тики от начала записи.</summary>
    public void WriteVideo(ReadOnlySpan<byte> annexB, long pts, long dts, bool keyframe)
    {
        if (_finished || _broken || VideoStalled) return;
        if (!_hasVideo && !keyframe) return;
        if (!_headerWritten) WriteHeader(_video.CtsUnits(pts - dts));

        // Время в единицах шкалы дорожки считается нарастающим итогом по промежуткам
        // между кадрами — так сетка остаётся ровной (см. Mp4VideoFormat.FrameRate).
        long units = !_hasVideo ? 0 : _lastVideoUnits + _video.ToUnits(dts - _lastVideoDts);

        if (_scratch.Length < annexB.Length + 64) _scratch = new byte[annexB.Length * 2 + 64];
        int size = VideoSamples.Write(_video.Codec, annexB, _scratch);
        if (size == 0) return;

        if (_videoPending.Samples.Count > 0)
        {
            // Обычно начинаем фрагмент с ключевого кадра. Если энкодер перестал
            // выдавать IDR, пишем продолжение GOP с настоящими флагами trun.
            // Первый же новый ключевой кадр снова открывает независимый фрагмент.
            long age = (units - _videoPending.FirstDts) * TimeSpan.TicksPerSecond / _video.Timescale;
            bool nextGop = keyframe && (age >= FragmentTicks || !_videoPending.Samples[0].Key);
            if (nextGop || age >= MaxFragmentTicks || _videoPending.Data.Length + size > MaxVideoPayload)
                Flush(nextVideoDts: units);
        }
        _videoPending.Data.Write(_scratch, 0, size);
        if (_videoPending.FirstDts < 0) _videoPending.FirstDts = units;
        _videoPending.Samples.Add((size, units, _video.CtsUnits(pts - dts), keyframe));
        _latestVideoPts = Math.Max(pts, _latestVideoPts);
        _lastVideoDts = dts;
        _hasVideo = true;
        _lastVideoUnits = units;
    }

    private long _lastVideoUnits;

    /// <summary>Кадр AAC дорожки <paramref name="track"/>. Время — 100-нс тики от начала записи.</summary>
    public void WriteAudio(int track, ReadOnlySpan<byte> frame, long pts)
    {
        if (_finished || _broken || VideoStalled || (uint)track >= (uint)_audio.Count || !_hasVideo) return;
        if (pts > _latestVideoPts + MaxAudioLeadTicks)
        {
            VideoStalled = true;
            return;
        }
        int rate = _audio[track].SampleRate;
        long position = pts * rate / 10_000_000;         // где кадр должен лежать, в сэмплах
        if (_audioNextDts[track] < 0)
        {
            if (pts < -Mp4AudioFormat.FrameSamples * 10_000_000L / rate / 2) return;
            _audioNextDts[track] = Math.Max(0, position);
        }
        else
        {
            // Кадры в дорожке идут подряд: разрыв (перезапуск звука) заполняем
            // тишиной, иначе весь звук после него съехал бы назад; налезающий на уже
            // записанное кадр пропускаем.
            long gap = position - _audioNextDts[track];
            if (gap < -Mp4AudioFormat.FrameSamples / 2) return;
            // Сдвига tfdt недостаточно. В обычном MP4 стык уже закрытого фрагмента
            // определяется суммой длительностей пакетов, включая настоящую тишину.
            if (gap > Mp4AudioFormat.FrameSamples / 2)
            {
                if (gap > 6L * 3600 * rate)
                    throw new InvalidDataException("Разрыв звука превышает шесть часов.");
                var silence = _audio[track].SilenceForGap();
                long missing = (gap + Mp4AudioFormat.FrameSamples / 2) / Mp4AudioFormat.FrameSamples;
                for (long m = 0; m < missing; m++) AppendAudio(track, silence);
            }
        }
        AppendAudio(track, frame);
    }

    private void AppendAudio(int track, ReadOnlySpan<byte> frame)
    {
        var pending = _audioPending[track];
        if (frame.Length > MaxAudioPayloadPerTrack)
            throw new InvalidDataException("Слишком большой пакет AAC");
        // При длинном разрыве живого звука отдаём тишину порциями. Для
        // незавершённого видео по-прежнему нужен следующий DTS.
        if (pending.Samples.Count >= MaxPendingAudioSamples ||
            pending.Data.Length + frame.Length > MaxAudioPayloadPerTrack)
            Flush(nextVideoDts: 0, audioOnly: true);
        pending.Data.Write(frame);
        if (pending.FirstDts < 0) pending.FirstDts = _audioNextDts[track];
        pending.Samples.Add((frame.Length, _audioNextDts[track], 0, true));
        _audioNextDts[track] += Mp4AudioFormat.FrameSamples;
    }

    /// <summary>Записать накопленное одним фрагментом.</summary>
    private void Flush(long nextVideoDts, bool audioOnly = false)
    {
        bool hasVideo = !audioOnly && _videoPending.Samples.Count > 0;
        bool hasAudio = _audioPending.Any(p => p.Samples.Count > 0);
        if (!hasVideo && !hasAudio) return;

        long moofOffset = _out.Position;
        var w = new BoxWriter();
        w.Begin("moof");
        w.BeginFull("mfhd", 0, 0);
        w.U32(++_sequence);
        w.End();

        // Смещения данных в trun отсчитываются от начала moof, а размер moof
        // зависит только от числа сэмплов — заполняем их вторым проходом.
        var dataOffsetFields = new List<int>();
        if (hasVideo)
            dataOffsetFields.Add(WriteTraf(w, 1, _videoPending, video: true, nextVideoDts));
        for (int i = 0; i < _audioPending.Length; i++)
            if (_audioPending[i].Samples.Count > 0)
                dataOffsetFields.Add(WriteTraf(w, i + 2, _audioPending[i], video: false, 0));
        w.End(); // moof

        long mdatSize = 8 + (hasVideo ? _videoPending.Data.Length : 0) + _audioPending.Sum(p => p.Data.Length);
        long cursor = w.Length + 8;
        int field = 0;
        if (hasVideo)
        {
            w.PatchU32(dataOffsetFields[field++], (uint)cursor);
            cursor += _videoPending.Data.Length;
        }
        foreach (var p in _audioPending)
        {
            if (p.Samples.Count == 0) continue;
            w.PatchU32(dataOffsetFields[field++], (uint)cursor);
            cursor += p.Data.Length;
        }

        try
        {
            _out.Write(w.Span);
            var header = new BoxWriter();
            header.U32((uint)mdatSize);
            header.FourCc("mdat");
            _out.Write(header.Span);
            if (hasVideo) _videoPending.Data.WriteTo(_out);
            foreach (var p in _audioPending) if (p.Samples.Count > 0) p.Data.WriteTo(_out);
            _out.Flush();
        }
        catch
        {
            // Фрагмент записался не целиком (кончилось место). Файл годен до
            // последнего целого фрагмента: запоминаем это и дальше ничего не пишем,
            // иначе повторный сброс лёг бы после битых байт и испортил оглавление.
            _broken = true;
            throw;
        }
        _lastGoodEnd = _out.Position;

        // Индекс для обычного оглавления — только после того, как фрагмент целиком на диске
        HasCompleteVideoFragment |= hasVideo;
        if (_videoIndex is { } videoIndex)
            IndexFragment(videoIndex, moofOffset + w.Length + 8, hasVideo, nextVideoDts);

        if (hasVideo)
        {
            // tfra всегда указывает на первый сэмпл. Продолжение GOP нельзя
            // объявлять точкой входа, даже если его данные уже на диске.
            if (_videoPending.Samples[0].Key) _randomAccess.Add((_videoPending.FirstDts, moofOffset));
            _videoEnd = nextVideoDts;
        }
        if (hasVideo) Reset(_videoPending);
        foreach (var p in _audioPending) Reset(p);
    }

    private void IndexFragment(Mp4Defragment.TrackIndex videoIndex, long chunkOffset, bool hasVideo, long nextVideoDts)
    {
        if (hasVideo)
        {
            Remember(videoIndex, _videoPending, chunkOffset, video: true, nextVideoDts);
            chunkOffset += _videoPending.Data.Length;
        }
        for (int i = 0; i < _audioPending.Length; i++)
        {
            if (_audioPending[i].Samples.Count == 0) continue;
            Remember(_audioIndex[i], _audioPending[i], chunkOffset, video: false, 0);
            chunkOffset += _audioPending[i].Data.Length;
        }

        long size = _fixedHeaderBytes + videoIndex.TableBytesUpperBound;
        foreach (var index in _audioIndex) size += index.TableBytesUpperBound;
        if (size <= _maxMoovBytes) return;

        // Все строки уже на диске в moof. Сохраняем фрагментированный MP4
        // вместо единого moov, который не смог бы прочитать сам редактор.
        _videoIndex = null;
        _audioIndex = [];
        Logging.Log.Warn("Recorder", "Индекс записи достиг предельного размера. Файл останется фрагментированным MP4.");
    }

    private static void Remember(Mp4Defragment.TrackIndex index, Pending p, long offset, bool video, long nextVideoDts)
    {
        if (index.FirstDts < 0) index.FirstDts = p.FirstDts;
        index.Chunks.Add((offset, p.Samples.Count));
        for (int i = 0; i < p.Samples.Count; i++)
        {
            var s = p.Samples[i];
            long next = i + 1 < p.Samples.Count
                ? p.Samples[i + 1].Dts
                : video ? nextVideoDts : s.Dts + Mp4AudioFormat.FrameSamples;
            index.Add(s.Size, (uint)Math.Max(1, next - s.Dts), s.Cts, s.Key);
        }
    }

    private static void Reset(Pending p)
    {
        p.Samples.Clear();
        p.Data.SetLength(0);
        p.FirstDts = -1;
    }

    /// <summary>traf одной дорожки; возвращает смещение поля data_offset внутри moof.</summary>
    private static int WriteTraf(BoxWriter w, int trackId, Pending p, bool video, long nextVideoDts)
    {
        w.Begin("traf");
        w.BeginFull("tfhd", 0, 0x020000);  // default-base-is-moof
        w.U32((uint)trackId);
        w.End();
        w.BeginFull("tfdt", 1, 0);
        w.U64((ulong)Math.Max(0, p.FirstDts));
        w.End();

        bool hasCts = video && p.Samples.Any(s => s.Cts != 0);
        // data-offset | duration | size | (флаги сэмпла для видео) | (cts)
        uint flags = 0x000001 | 0x000100 | 0x000200 | (video ? 0x000400u : 0) | (hasCts ? 0x000800u : 0);
        w.BeginFull("trun", hasCts ? (byte)1 : (byte)0, flags);
        w.U32((uint)p.Samples.Count);
        int dataOffsetField = w.Length;
        w.I32(0);
        for (int i = 0; i < p.Samples.Count; i++)
        {
            var s = p.Samples[i];
            long next = i + 1 < p.Samples.Count
                ? p.Samples[i + 1].Dts
                : video ? nextVideoDts : s.Dts + Mp4AudioFormat.FrameSamples;
            w.U32((uint)Math.Max(1, next - s.Dts));
            w.U32((uint)s.Size);
            if (video) w.U32(s.Key ? 0x02000000u : 0x01010000u);
            if (hasCts) w.I32(s.Cts);
        }
        w.End();
        w.End();
        return dataOffsetField;
    }

    /// <summary>
    /// Дописать хвост и закрыть файл. <paramref name="lastFrameTicks"/> —
    /// длительность последнего кадра видео.
    /// </summary>
    public void Finish(long lastFrameTicks) => Finish(lastFrameTicks, null);

    internal void Finish(long lastFrameTicks, long? audioEndTicks)
    {
        if (_finished) return;
        _finished = true;
        if (!_headerWritten) return;   // ни одного кадра — писать нечего
        if (_broken)
        {
            TruncateBrokenFragment();
            return;
        }
        if (VideoStalled) audioEndTicks = _latestVideoPts + lastFrameTicks;
        if (audioEndTicks is long endTicks) TrimPendingAudio(endTicks);
        try { Flush(_hasVideo ? _lastVideoUnits + _video.ToUnits(lastFrameTicks) : 0); }
        catch when (_broken)
        {
            TruncateBrokenFragment();
            throw;
        }

        // mfra: таблица быстрого перехода по фрагментам — для перемотки.
        if (_randomAccess.Count > 0)
        {
            _mfraOffset = _out.Position;
            var w = new BoxWriter();
            w.Begin("mfra");
            w.BeginFull("tfra", 1, 0);
            w.U32(1);                  // track_ID видео
            w.U32(0);                  // размеры полей номеров — по байту
            w.U32((uint)_randomAccess.Count);
            foreach (var (time, moof) in _randomAccess)
            {
                w.U64((ulong)Math.Max(0, time));
                w.U64((ulong)moof);
                w.U8(1); w.U8(1); w.U8(1);
            }
            w.End();
            w.BeginFull("mfro", 0, 0);
            w.U32((uint)(w.Length + 4));
            w.End();
            w.End();
            _out.Write(w.Span);
        }

        // Общая длительность в mehd (шкала фильма — миллисекунды)
        long end = _out.Position;
        _out.Position = _mehdOffset;
        var d = new BoxWriter();
        d.U64(Mp4Boxes.ToMovie(_videoEnd, _video.Timescale));
        _out.Write(d.Span);
        _out.Position = end;
        _out.Flush();

        // Обычное оглавление добавляется, пока оно помещается в лимит чтения.
        ConvertToProgressive();
    }

    private void TruncateBrokenFragment()
    {
        // Писать хвост после сбоя нельзя: оставляем только целые фрагменты.
        try
        {
            _out.SetLength(_lastGoodEnd);
            _out.Flush();
        }
        catch (Exception ex)
        {
            // Не подменяем ошибку первоначальной записи ошибкой отката.
            Logging.Log.Warn("Recorder", $"Не удалось обрезать повреждённый фрагмент на {_lastGoodEnd} байт: {ex.Message}");
        }
    }

    private void TrimPendingAudio(long endTicks)
    {
        for (int i = 0; i < _audioPending.Length; i++)
        {
            var pending = _audioPending[i];
            long limit = endTicks * _audio[i].SampleRate / 10_000_000;
            int keep = pending.Samples.Count;
            long bytes = pending.Data.Length;
            while (keep > 0 && pending.Samples[keep - 1].Dts >= limit)
                bytes -= pending.Samples[--keep].Size;
            if (keep == pending.Samples.Count) continue;
            pending.Samples.RemoveRange(keep, pending.Samples.Count - keep);
            pending.Data.SetLength(bytes);
        }
    }

    /// <summary>
    /// Сделать из фрагментированного файла обычный, не трогая данные (см.
    /// <see cref="Mp4Defragment"/>). Пока запись идёт, файл остаётся фрагментированным
    /// и переживает падение; превращение — только в самом конце.
    /// </summary>
    private void ConvertToProgressive()
    {
        if (_headerMoovOffset < 0 || _videoIndex == null || _videoIndex.Sizes.Count == 0) return;
        var tracks = new List<Mp4Defragment.Track>
        {
            new(1, false, _video.Timescale, _video.Width, _video.Height, "Video",
                SampleDescription(w => _video.WriteSampleEntry(w)), _ctsShift, _videoIndex)
        };
        for (int i = 0; i < _audio.Count; i++)
        {
            if (_audioIndex[i].Sizes.Count == 0) continue;
            var format = _audio[i];
            tracks.Add(new(i + 2, true, format.SampleRate, 0, 0, format.Name,
                           SampleDescription(w => format.WriteSampleEntry(w)), 0, _audioIndex[i]));
        }
        // В новом файле всегда есть заглушка mdat. Позиции всех moof нужны
        // лишь конвертеру старых файлов без заглушки.
        Mp4Defragment.Finalize(_out, tracks, _headerMoovOffset, [], _mfraOffset, _placeholderOffset);
    }

    private static byte[] SampleDescription(Action<BoxWriter> entry)
    {
        var w = new BoxWriter();
        w.BeginFull("stsd", 0, 0);
        w.U32(1);
        entry(w);
        w.End();
        return w.ToArray();
    }

    public void Dispose()
    {
        _videoIndex = null;
        _audioIndex = [];
        _videoPending.Data.Dispose();
        foreach (var p in _audioPending) p.Data.Dispose();
    }
}
