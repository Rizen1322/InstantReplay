using System.Buffers.Binary;
using Aura.Core.Saving.Mp4;
using Xunit;

namespace InstantReplay.Tests;

public partial class Mp4MuxerTests
{
    private static Mp4Defragment.Track IndexedVideo(Mp4Defragment.TrackIndex index)
    {
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1920, 1080, [], H264Clip(1)[0].Item1);
        var stsd = new BoxWriter();
        stsd.BeginFull("stsd", 0, 0);
        stsd.U32(1);
        format.WriteSampleEntry(stsd);
        stsd.End();
        return new(1, false, 90_000, 1920, 1080, "Test", stsd.ToArray(), 0, index);
    }

    [Fact]
    public void Four_hours_at_240_fps_need_no_per_frame_arrays_for_constant_samples()
    {
        const int count = 4 * 3600 * 240;
        var index = new Mp4Defragment.TrackIndex();
        for (int i = 0; i < count; i++)
        {
            if (i % 480 == 0) index.Chunks.Add((8 + i, 480));
            index.Add(1, 375, 0, i % 480 == 0);
        }
        Assert.Equal(0, index.Sizes.DensePages + index.Durations.DensePages + index.Cts.DensePages);
        var moov = Mp4Defragment.BuildMoov([IndexedVideo(index)], co64: false);
        Assert.True(moov.Length < 100_000);
        Assert.Equal(20, Find(moov, "moov/trak/mdia/minf/stbl/stsz").Size);
        string path = Path.GetTempFileName();
        try
        {
            // Синтетическая раскладка mdat для проверки таблиц, без декодирования H.264.
            using (var file = File.Create(path))
            {
                Span<byte> header = stackalloc byte[8];
                BinaryPrimitives.WriteUInt32BigEndian(header, 8 + count);
                "mdat"u8.CopyTo(header[4..]);
                file.Write(header);
                file.Position = 8 + count;
                file.Write(moov);
            }
            long before = GC.GetAllocatedBytesForCurrentThread();
            var recording = Mp4Recording.Inspect(path);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            recording.Require(14_400, 0, count);
            Assert.InRange(bytes, 0, 1 << 20);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Variable_duration_and_signed_cts_roundtrip_over_page_and_chunk_boundaries(bool co64)
    {
        var index = new Mp4Defragment.TrackIndex();
        long offset = co64 ? (1L << 33) : 1024;
        int[] counts = [1023, 1, 1024, 1025, 1517];
        foreach (int count in counts)
        {
            index.Chunks.Add((offset, count));
            for (int k = 0; k < count; k++)
            {
                int i = index.Sizes.Count;
                int size = 100 + i % 21;
                index.Add(size, (uint)(i < 2048 ? 375 : 374 + i % 3), (i % 3 - 1) * 375, k == 0);
                offset += size;
            }
            offset += 73;
        }
        Assert.Equal(3, index.Durations.DensePages);
        var moov = Mp4Defragment.BuildMoov([IndexedVideo(index)], co64);
        var actual = Assert.Single(Mp4Trim.ReadTracks(moov));
        Assert.Equal(counts.Sum(), actual.Sizes.Length);
        int at = 0;
        long dts = 0;
        foreach (var (start, count) in index.Chunks)
        {
            long cursor = start;
            for (int j = 0; j < count; j++, at++)
            {
                Assert.Equal(cursor, actual.Offsets[at]);
                Assert.Equal(dts, actual.Dts[at]);
                Assert.Equal(index.Sizes[at], actual.Sizes[at]);
                Assert.Equal(index.Durations[at], actual.Duration(at));
                Assert.Equal(index.Cts[at], actual.Cts[at]);
                Assert.Equal(j == 0, actual.Key[at]);
                dts += index.Durations[at];
                cursor += index.Sizes[at];
            }
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => index.Sizes[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => index.Durations[at]);
    }

    [Fact]
    public void Checking_fragmented_fallback_does_not_rebuild_the_discarded_sample_index()
    {
        const int count = 4 * 3600 * 240;
        var source = CrashedRecording(300);
        var head = Find(source, "moof").Offset;
        var mdhd = Find(source, "moov/trak/mdia/mdhd").Offset;
        int timescale = mdhd + (source[mdhd + 8] == 1 ? 28 : 20);
        BinaryPrimitives.WriteUInt32BigEndian(source.AsSpan(timescale), 90_000);
        var moof = new BoxWriter();
        moof.Begin("moof");
        moof.Begin("traf");
        moof.BeginFull("tfhd", 0, 0x020018);
        moof.U32(1);
        moof.U32(375);
        moof.U32(1);
        moof.End();
        moof.BeginFull("trun", 0, 1);
        moof.U32(count);
        int start = moof.Length;
        moof.U32(0);
        moof.End();
        moof.End();
        moof.End();
        moof.PatchU32(start, (uint)moof.Length + 8);
        moof.U32(8 + count);
        moof.FourCc("mdat");
        string path = Path.GetTempFileName();
        try
        {
            using (var file = File.Create(path))
            {
                file.Write(source.AsSpan(0, head));
                file.Write(moof.Span);
                file.SetLength(file.Position + count);
            }
            long before = GC.GetAllocatedBytesForCurrentThread();
            var actual = Mp4Recording.Inspect(path);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            actual.Require(14_400, 0, count);
            Assert.InRange(bytes, 0, 1 << 20);
            before = GC.GetAllocatedBytesForCurrentThread();
            var timing = Assert.Single(Mp4Trim.ReadTrackTimings(path));
            using var audio = new Mp4AudioSource(path, default);
            bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, audio.TrackCount);
            Assert.Equal(14_400, timing.MediaDurationSeconds);
            Assert.InRange(bytes, 0, 1 << 20);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Oversize_index_keeps_complete_fragments_and_can_still_be_verified()
    {
        var frames = H264Clip(360);
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 1920, 1080, [], frames[0].Item1)
            with { FrameRate = 60 };
        var game = new Mp4AudioFormat(48000, 2, Mp4AudioFormat.AacLcConfig(48000, 2), 128000, "Game");
        string path = Path.GetTempFileName();
        try
        {
            using (var file = File.Create(path))
            using (var writer = new FragmentedMp4Writer(file, format, [game], maxMoovBytes: 1024))
            {
                int audio = 0;
                for (int i = 0; i < frames.Count; i++)
                {
                    long time = i * TimeSpan.TicksPerSecond / 60;
                    writer.WriteVideo(frames[i].Item1, time, time, frames[i].Item2);
                    while (audio * 1024L * TimeSpan.TicksPerSecond / 48000 <= time)
                        writer.WriteAudio(0, [0x21, 0x10], audio++ * 1024L * TimeSpan.TicksPerSecond / 48000);
                }
                writer.Finish(TimeSpan.TicksPerSecond / 60);
                Assert.True(writer.HasCompleteVideoFragment);
            }
            Assert.True(Mp4Defragment.IsFragmented(path));
            Assert.True(CountTopLevel(File.ReadAllBytes(path), "moof") >= 3);
            Mp4Recording.Inspect(path).Require(6, 1, 360);
            var timings = Mp4Trim.ReadTrackTimings(path);
            Assert.Equal(2, timings.Count);
            Assert.All(timings, t =>
            {
                Assert.False(t.HasGaps);
                Assert.InRange(t.MediaDurationSeconds, 5.98, 6.022);
            });
            using var sound = new Mp4AudioSource(path, default);
            Assert.Equal(1, sound.TrackCount);
            var selected = sound.Select(0, default);
            Assert.Equal(48000, selected.SampleRate);
            Assert.Equal(2, selected.Channels);
            Assert.Equal(new byte[] { 0x21, 0x10 }, selected.ReadPacket(240).ToArray());
            Assert.Equal(240 * 1024, selected.PacketStart(240));
            Assert.Throws<InvalidDataException>(() => sound.Select(1, default));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Constant_size_table_is_validated_before_the_editor_allocates_for_every_sample()
    {
        var index = new Mp4Defragment.TrackIndex();
        index.Chunks.Add((8, 3));
        for (int i = 0; i < 3; i++) index.Add(100, 375, 0, true);
        var moov = Mp4Defragment.BuildMoov([IndexedVideo(index)], co64: false);
        var sizes = Find(moov, "moov/trak/mdia/minf/stbl/stsz");
        BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(sizes.Offset + 16), 1_000_000);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => Mp4Trim.ReadTracks(moov));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1 << 20);
        Assert.Throws<InvalidDataException>(() => Mp4Keyframes.FromMoov(moov));
    }

    [Fact]
    public void Windows_video_can_end_with_a_zero_delta_sample_only_on_import()
    {
        var index = new Mp4Defragment.TrackIndex();
        index.Chunks.Add((8, 3));
        index.Add(100, 3000, 0, true);
        index.Add(100, 3000, 0, false);
        index.Add(100, 1, 0, true);
        var moov = Mp4Defragment.BuildMoov([IndexedVideo(index)], co64: false);
        var timing = Find(moov, "moov/trak/mdia/minf/stbl/stts");
        BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(timing.Offset + 28), 0);
        var track = Assert.Single(Mp4Trim.ReadTracks(moov));
        Assert.Equal([0L, 3000L, 6000L], track.Dts);
        Assert.Equal(0u, track.LastDuration);
        Assert.Throws<InvalidDataException>(() => Mp4Trim.ProgressiveSamples(moov).Single().Expand());
        var handler = Find(moov, "moov/trak/mdia/hdlr");
        "soun"u8.CopyTo(moov.AsSpan(handler.Offset + 16));
        Assert.Throws<InvalidDataException>(() => Mp4Trim.ReadTracks(moov));
        "vide"u8.CopyTo(moov.AsSpan(handler.Offset + 16));
        BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(timing.Offset + 20), 0);
        Assert.Throws<InvalidDataException>(() => Mp4Trim.ReadTracks(moov));
    }

    [Fact]
    public void Invalid_sync_entries_are_rejected_by_both_keyframe_search_and_trim()
    {
        var index = new Mp4Defragment.TrackIndex();
        index.Chunks.Add((8, 3));
        for (int i = 0; i < 3; i++) index.Add(100, 375, 0, i != 1);
        var moov = Mp4Defragment.BuildMoov([IndexedVideo(index)], co64: false);
        var sync = Find(moov, "moov/trak/mdia/minf/stbl/stss");
        BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(sync.Offset + 20), 1);
        Assert.Throws<InvalidDataException>(() => Mp4Keyframes.FromMoov(moov));
        Assert.Throws<InvalidDataException>(() => Mp4Trim.ReadTracks(moov));
    }

    [Theory]
    [InlineData("stts", 16, 8)]
    [InlineData("stts", 16, 10)]
    [InlineData("ctts", 16, 8)]
    [InlineData("stss", 16, 10)]
    [InlineData("stsc", 20, 10)]
    [InlineData("stco", 12, 2)]
    public void Invalid_sample_counts_fail_before_publication(string table, int offset, uint value)
    {
        var index = new Mp4Defragment.TrackIndex();
        index.Chunks.Add((8, 9));
        for (int i = 0; i < 9; i++) index.Add(100 + i, 375, 1, i == 0);
        var moov = Mp4Defragment.BuildMoov([IndexedVideo(index)], co64: false);
        var box = Find(moov, "moov/trak/mdia/minf/stbl/" + table);
        Assert.True(box.Offset > 0);
        BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(box.Offset + offset), value);
        Assert.Throws<InvalidDataException>(() => Mp4Trim.ReadTracks(moov));
    }
}
