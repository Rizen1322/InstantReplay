using Aura.Core.Capture;
using Aura.Core.Logging;
using Aura.Core.Settings;

namespace Aura.Core.Encoding;

/// <summary>В MFT подтверждение формата состоит из двух последовательных операций.</summary>
internal static class MftFormatNegotiation
{
    internal static bool Configure(bool preferTenBit, VideoCodec codec, Action<bool> setOutput, Action<bool> setInput)
    {
        bool tenBit = preferTenBit;
        while (true)
        {
            string stage = codec == VideoCodec.H264 ? "High" : tenBit ? "Main10" : "Main8";
            try
            {
                setOutput(tenBit);
                stage = tenBit ? "P010" : "NV12";
                setInput(tenBit);
                return tenBit;
            }
            catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or System.Runtime.InteropServices.COMException)
            {
                int hr = ex is SharpGen.Runtime.SharpGenException sharp ? sharp.ResultCode.Code : ex.HResult;
                string message = $"MFT {codec} не принял формат {stage} (0x{hr:X8}): {ex.Message}";
                if (!tenBit || DeviceLoss.IsDeviceLost(ex) || hr == unchecked((int)0x8007000E))
                    throw new FormatFailure(message, hr, ex);
                Log.Warn("Encoder", $"{message}. Повторяю с Main8 и NV12");
                tenBit = false;
            }
        }
    }

    private sealed class FormatFailure : InvalidOperationException
    {
        internal FormatFailure(string message, int hr, Exception inner) : base(message, inner) => HResult = hr;
    }
}
