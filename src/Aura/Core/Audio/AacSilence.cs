namespace Aura.Core.Audio;

// AAC-LC raw_data_block for 1024 zero samples. One SCE or one CPE with two
// independent channels, max_sfb=0, no spectral coefficients, ID_END and padding.
internal static class AacSilence
{
    internal static ReadOnlySpan<byte> Packet(int channels) => channels switch
    {
        1 => [0, 0, 0, 0x07],
        2 => [0x20, 0, 0, 0, 0, 0, 0x0e],
        _ => throw new InvalidDataException("Нет кадра тишины для такой раскладки AAC.")
    };
}
