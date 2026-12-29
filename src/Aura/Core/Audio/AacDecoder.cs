using System.Runtime.InteropServices;
using Vortice.MediaFoundation;

namespace Aura.Core.Audio;

/// <summary>
/// Декодирование кадров AAC в float PCM штатным декодером Windows (CLSID_CMSAACDecMFT).
/// Есть в любой Windows, в отличие от декодеров HEVC и AV1. Нужен редактору: свести
/// игру и микрофон во фрагменте без ffmpeg.
///
/// Пара с <see cref="AacEncoder"/> проверена замером: сквозная задержка нулевая,
/// кадр N даёт сэмплы [N·1024, N·1024 + 1024) — время считается подряд по кадрам.
/// </summary>
public sealed class AacDecoder : IDisposable
{
    private static readonly Guid ClsidAacDecoder = new("32D186A7-218F-4C75-8876-DD77273A8999");

    private readonly IMFTransform _transform;
    private int _outputSize;
    private long? _lastInput;
    private bool _completed;
    private byte[] _outBuffer = new byte[16384];

    public int Channels { get; }

    public AacDecoder(int sampleRate, int channels, byte[] audioSpecificConfig)
    {
        Channels = channels;
        _transform = AacTransform.Create(ClsidAacDecoder);
        try
        {
            // MF_MT_USER_DATA декодера — хвост HEAACWAVEINFO (12 байт) и AudioSpecificConfig:
            // тот же формат, что отдаёт энкодер (см. Mp4AudioFormat.AscFromMfUserData)
            var userData = new byte[12 + audioSpecificConfig.Length];
            audioSpecificConfig.CopyTo(userData, 12);
            using (var input = MediaFactory.MFCreateMediaType())
            {
                input.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
                input.Set(MediaTypeAttributeKeys.Subtype, AudioFormatGuids.Aac);
                input.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, (uint)sampleRate);
                input.Set(MediaTypeAttributeKeys.AudioNumChannels, (uint)channels);
                input.Set(MediaTypeAttributeKeys.AacPayloadType, 0u);   // сырой AAC, без ADTS
                input.SetBlob(MediaTypeAttributeKeys.UserData, userData);
                _transform.SetInputType(0, input, 0);
            }
            // Выход берём из предложенных декодером: собранный вручную тип он отвергает
            // (у него свои обязательные атрибуты). Нужен float с тем же числом каналов.
            SelectOutputType();
            UpdateOutputSize();
            _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
        }
        catch
        {
            _transform.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Выбрать выходной тип из предложенных декодером: вручную собранный он отвергает
    /// (у него свои обязательные атрибуты), нужен float с тем же числом каналов.
    /// Вызывается и в конструкторе, и после MF_E_TRANSFORM_STREAM_CHANGE.
    /// </summary>
    private void SelectOutputType()
    {
        for (int index = 0; ; index++)
        {
            IMFMediaType offered;
            try { offered = _transform.GetOutputAvailableType(0, index); }
            catch (SharpGen.Runtime.SharpGenException ex) when (ex.ResultCode == ResultCode.NoMoreTypes) { break; }
            using (offered)
            {
                if (offered.GetGUID(MediaTypeAttributeKeys.Subtype) != AudioFormatGuids.Float ||
                    offered.GetUInt32(MediaTypeAttributeKeys.AudioNumChannels) != (uint)Channels) continue;
                _transform.SetOutputType(0, offered, 0);
                return;
            }
        }
        throw new NotSupportedException("декодер AAC не отдаёт float");
    }

    /// <summary>Буфер выхода по фактическому типу; после смены формата меньше прежнего не берём.</summary>
    private void UpdateOutputSize()
    {
        _outputSize = Math.Max(_outputSize,
            Math.Max(_transform.GetOutputStreamInfo(0).Size, 1024 * Channels * 4 * 2));
    }

    /// <summary>Декодировать кадр; сэмплы (чередование каналов) дописываются в <paramref name="pcm"/>.</summary>
    public void Decode(ReadOnlySpan<byte> frame, long ptsTicks, List<float> pcm)
    {
        if (_completed) throw new InvalidOperationException("Передача AAC после завершения декодирования");
        using (var buffer = MediaFactory.MFCreateMemoryBuffer(frame.Length))
        using (var sample = MediaFactory.MFCreateSample())
        {
            buffer.Lock(out IntPtr ptr, out _, out _);
            try { unsafe { frame.CopyTo(new Span<byte>((void*)ptr, frame.Length)); } }
            finally { buffer.Unlock(); }
            buffer.CurrentLength = frame.Length;
            sample.AddBuffer(buffer);
            sample.SampleTime = ptsTicks;
            _transform.ProcessInput(0, sample, 0);
        }
        _lastInput = ptsTicks;
        Drain(pcm);
    }

    /// <summary>Добавить оставшийся PCM в конец списка, закрыв ввод.</summary>
    public void Complete(List<float> pcm)
    {
        if (_completed) return;
        _completed = true;
        if (_lastInput is null) return;
        _transform.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero);
        _transform.ProcessMessage(TMessageType.MessageCommandDrain, UIntPtr.Zero);
        Drain(pcm);
    }

    private void Drain(List<float> pcm)
    {
        // Смен формата подряд может быть несколько (SBR/PS у HE-AAC), но не бесконечно.
        for (int renegotiated = 0; ;)
        {
            using var sample = MediaFactory.MFCreateSample();
            using (var buffer = MediaFactory.MFCreateMemoryBuffer(_outputSize))
                sample.AddBuffer(buffer);
            var output = new OutputDataBuffer { StreamID = 0, Sample = sample };
            var hr = _transform.ProcessOutput(ProcessOutputFlags.None, 1, ref output, out _);
            output.Events?.Dispose();

            switch (AacTransform.CheckOutput(hr.Code, _lastInput, renegotiated))
            {
                case AacOutput.NeedInput:
                    return;
                case AacOutput.Renegotiate:
                    renegotiated++;
                    SelectOutputType();
                    UpdateOutputSize();
                    continue;
            }

            using var contiguous = sample.ConvertToContiguousBuffer();
            contiguous.Lock(out IntPtr ptr, out _, out int length);
            try
            {
                if (_outBuffer.Length < length) _outBuffer = new byte[length * 2];
                Marshal.Copy(ptr, _outBuffer, 0, length);
            }
            finally { contiguous.Unlock(); }
            if (length == 0 || length % (Channels * sizeof(float)) != 0)
                throw new InvalidDataException($"Некорректная длина PCM {length}, каналов {Channels}");
            pcm.AddRange(MemoryMarshal.Cast<byte, float>(_outBuffer.AsSpan(0, length)));
        }
    }

    public void Dispose() => AacTransform.EndStreaming(_transform);
}
