using Aura.Core.Audio;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ProcessAudioPlanTests
{
    private static readonly HashSet<string> Selected = new(StringComparer.OrdinalIgnoreCase) { "Game", "Voice" };

    [Fact]
    public void Every_independent_instance_is_included_and_nested_apps_are_counted_once()
    {
        AudioProcess[] running = [
            new(1, 0, 100, "game"), new(2, 1, 110, "Helper"),
            new(3, 2, 120, "Voice"), new(4, 1, 150, "Game"), new(5, 0, 200, "GAME"),
            new(6, 9, 200, "Other"), new(7, 9, 202, "voice"), new(8, 7, 205, "voice")
        ];
        Assert.Equal([1, 5, 7], ProcessAudioPlan.Select(running, Selected).Select(p => p.Id));
        Assert.Equal([3, 4, 5, 7], ProcessAudioPlan.Select(running.Skip(1), Selected).Select(p => p.Id));
    }

    [Fact]
    public void Reused_parent_id_does_not_hide_a_running_game()
    {
        var old = new AudioProcess(15, 0, 120, "Voice");
        var reused = old with { Started = 250 };
        var game = new AudioProcess(20, 15, 150, "Game");
        Assert.Equal([old], ProcessAudioPlan.Select([game, old], Selected));
        Assert.Equal([reused, game], ProcessAudioPlan.Select([game, reused], Selected));
        Assert.Equal([game], ProcessAudioPlan.Select([game, new(15, 15, 120, "Helper")], Selected));
    }

    [Fact]
    public void Inaccessible_intermediate_process_is_a_link_but_never_a_target()
    {
        var root = new AudioProcess(15, 0, 100, "Game");
        var middle = new AudioProcess(16, 15, null, "Voice");
        var child = new AudioProcess(20, 16, 120, "Voice");
        Assert.Equal([root], ProcessAudioPlan.Select([root, middle, child], Selected));
        Assert.Equal([child], ProcessAudioPlan.Select([middle, child], Selected));
        var unrelated = root with { Started = 250 };
        Assert.Equal([unrelated, child], ProcessAudioPlan.Select([unrelated, middle, child], Selected));
        Assert.Equal([child], ProcessAudioPlan.Select([middle with { ParentId = 20 }, child], Selected));
    }

    [Fact]
    public void Mixture_of_two_independent_programmes_matches_both_markers_and_silences_after_exit()
    {
        const int frames = 4800;
        var roots = ProcessAudioPlan.Select([
            new(1, 0, 10, "Game"), new(2, 1, 12, "Voice"), new(3, 0, 13, "Game")
        ], Selected);
        var sources = roots.Select(p =>
        {
            var timeline = new AudioTimeline(0, 2);
            float[] tone = new float[(frames + 200) * 2];
            for (int i = 0; i < tone.Length / 2; i++)
                tone[2 * i] = tone[2 * i + 1] = Sample(p.Id == 3 ? 880 : 440, i);
            timeline.Push(tone, tone.Length / 2, AudioTimeline.Rate, 0, false);
            return timeline;
        }).ToArray();
        float[] mixed = new float[frames * 2], scratch = new float[frames * 2];
        ProcessAudioPlan.Read(sources, 0, mixed, scratch);
        for (int frame = 100; frame < frames; frame++)
        {
            Assert.InRange(Math.Abs(mixed[2 * frame] - Sample(440, frame) - Sample(880, frame)), 0, .0005);
            Assert.Equal(mixed[2 * frame], mixed[2 * frame + 1]);
        }
        ProcessAudioPlan.Read([], frames, mixed, scratch);
        Assert.All(mixed, value => Assert.Equal(0f, value));

        static float Sample(int hz, int frame) => .18f * (float)Math.Sin(2 * Math.PI * hz * frame / AudioTimeline.Rate);
    }
}
