using System.Runtime.InteropServices;
using Aura.Core.Logging;
using Vortice.MediaFoundation;

namespace Aura.Core.Audio;

internal enum AacOutput { Packet, NeedInput, Renegotiate }

internal static class AacTransform
{
    public static IMFTransform Create(Guid clsid)
    {
        var type = Type.GetTypeFromCLSID(clsid, throwOnError: true)!;
        object instance = Activator.CreateInstance(type)!;
        IntPtr unknown = Marshal.GetIUnknownForObject(instance);
        try
        {
            Guid iid = typeof(IMFTransform).GUID;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in iid, out IntPtr transform));
            return new IMFTransform(transform);
        }
        finally
        {
            Marshal.Release(unknown);
            Marshal.FinalReleaseComObject(instance);
        }
    }

    // У декодера можно выбрать новый формат PCM. Для кодировщика смена параметров
    // AAC посреди одной дорожки MP4 требует восстановления на уровне движка.
    public static AacOutput CheckOutput(int hr, long? ticks, int? decoderChanges = null)
    {
        if (hr == 0) return AacOutput.Packet;
        if (hr == ResultCode.TransformNeedMoreInput.Code) return AacOutput.NeedInput;
        if (hr == ResultCode.TransformStreamChange.Code && decoderChanges is int count)
        {
            if (count < 8) return AacOutput.Renegotiate;
            throw new COMException($"AAC 0x{hr:X8}, формат не согласован после 8 попыток, PTS {ticks}", hr);
        }
        string position = decoderChanges.HasValue ? "декодер, PTS" : "кодер, последний конец";
        throw new COMException($"AAC ProcessOutput 0x{hr:X8}, {position} {ticks}", hr);
    }

    public static void EndStreaming(IMFTransform transform)
    {
        try { transform.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero); }
        catch (Exception ex) { Log.Warn("Audio", $"Завершение потока AAC: {ex.Message}"); }
        finally { transform.Dispose(); }
    }
}
