using Aura.Core.Encoding;
using Xunit;

namespace InstantReplay.Tests;

public sealed class EncoderQueueAdmissionPolicyTests
{
    [Fact]
    public void Duplicate_appends_while_queue_has_capacity()
    {
        Assert.Equal(
            EncoderQueueAdmission.Append,
            EncoderQueueAdmissionPolicy.Decide(
                incomingDuplicate: true,
                queueDepth: 3,
                maximumDepth: 33,
                firstDuplicateIndex: -1));
        Assert.Equal(
            EncoderQueueAdmission.Append,
            EncoderQueueAdmissionPolicy.Decide(true, 8, 33, -1));
    }

    [Fact]
    public void Duplicate_never_evicts_from_a_full_queue()
    {
        Assert.Equal(
            EncoderQueueAdmission.RejectDuplicate,
            EncoderQueueAdmissionPolicy.Decide(true, 33, 33, 5));
    }

    [Fact]
    public void Duplicate_can_fill_the_last_free_slot()
    {
        Assert.Equal(
            EncoderQueueAdmission.Append,
            EncoderQueueAdmissionPolicy.Decide(true, 32, 33, -1));
    }

    [Fact]
    public void Real_frame_evicts_oldest_duplicate_before_any_real_frame()
    {
        Assert.Equal(
            EncoderQueueAdmission.EvictDuplicate,
            EncoderQueueAdmissionPolicy.Decide(false, 33, 33, 6));
    }

    [Fact]
    public void Full_all_real_queue_evicts_oldest_real_frame()
    {
        Assert.Equal(
            EncoderQueueAdmission.EvictOldestReal,
            EncoderQueueAdmissionPolicy.Decide(false, 33, 33, -1));
    }

    [Fact]
    public void Non_full_real_queue_appends_without_eviction()
    {
        Assert.Equal(
            EncoderQueueAdmission.Append,
            EncoderQueueAdmissionPolicy.Decide(false, 32, 33, 4));
    }

    [Theory]
    [InlineData(0, 1, true)]
    [InlineData(1, 1, false)]
    [InlineData(1, 20, true)]
    [InlineData(8, 20, true)]
    [InlineData(19, 20, true)]
    [InlineData(20, 20, false)]
    public void Repeat_admission_depends_only_on_free_slots(int depth, int capacity, bool append)
    {
        Assert.Equal(append ? EncoderQueueAdmission.Append : EncoderQueueAdmission.RejectDuplicate,
            EncoderQueueAdmissionPolicy.Decide(true, depth, capacity, -1));
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 0)]
    [InlineData(0, -1)]
    [InlineData(2, 1)]
    public void Invalid_queue_shape_is_detected_before_any_eviction(int depth, int capacity)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            EncoderQueueAdmissionPolicy.Decide(false, depth, capacity, -1));
    }
}
