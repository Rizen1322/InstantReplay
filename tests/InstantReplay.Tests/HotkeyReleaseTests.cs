using System.Reflection;
using System.Runtime.InteropServices;
using Aura.Core.Hotkeys;
using Aura.Core.Settings;
using Xunit;

namespace InstantReplay.Tests;

public sealed class HotkeyReleaseTests
{
    [Fact]
    public void Consumed_mouse_button_release_does_not_leak_to_the_game()
    {
        using var hotkeys = new HotkeyService(new SettingsManager());
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var consumed = (HashSet<uint>)typeof(HotkeyService).GetField("_consumedKeys", flags)!.GetValue(hotkeys)!;
        consumed.Add(5);
        IntPtr data = Marshal.AllocHGlobal(32);
        try
        {
            Marshal.WriteInt32(data, 8, 1 << 16); // XBUTTON1
            var result = typeof(HotkeyService).GetMethod("MouseHookCallback", flags)!
                .Invoke(hotkeys, [0, new IntPtr(0x020C), data]); // WM_XBUTTONUP
            Assert.Equal(new IntPtr(1), result);
            Assert.Empty(consumed);
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    [Theory]
    [InlineData("Ctrl+Q", 0x11, 0xA2, 0x51)]
    [InlineData("Ctrl+Q", 0x11, 0xA3, 0x51)]
    [InlineData("Shift+F12", 0x10, 0xA0, 0x7B)]
    [InlineData("Alt+Mouse4", 0x12, 0xA5, 0x05)]
    [InlineData("Win+Mouse5", 0x5C, 0x5C, 0x06)]
    public void Releasing_required_modifier_mutes_immediately_even_before_async_state_updates(
        string combo, int modifier, int released, int main)
    {
        using var settings = new SettingsManager();
        settings.Current.HotkeyPushToTalk = combo;
        var held = new HashSet<int> { modifier, released, main };
        using var hotkeys = new HotkeyService(settings, held.Contains);
        var raised = new List<bool>();
        hotkeys.PushToTalkChanged += (value, _) => raised.Add(value);
        hotkeys.TrackPushToTalk((uint)main, true);
        hotkeys.TrackPushToTalk((uint)main, true);
        Assert.Equal([true], raised);
        hotkeys.TrackPushToTalk((uint)released, false);
        Assert.Equal([true, false], raised);
        hotkeys.TrackPushToTalk((uint)released, true);
        hotkeys.TrackPushToTalk((uint)main, false);
        hotkeys.ResetStuckPushToTalk();
        Assert.Equal([true, false], raised);
    }

    [Fact]
    public void Main_button_release_and_extra_modifiers_do_not_reorder_microphone_events()
    {
        using var settings = new SettingsManager();
        settings.Current.HotkeyPushToTalk = "Ctrl+Alt+Q";
        var held = new HashSet<int> { 0x10, 0x11, 0xA2, 0xA3 };
        using var hotkeys = new HotkeyService(settings, held.Contains);
        var raised = new List<bool>();
        hotkeys.PushToTalkChanged += (value, _) => raised.Add(value);
        hotkeys.TrackPushToTalk('Q', true);
        hotkeys.TrackPushToTalk('Q', false);
        Assert.Empty(raised);
        held.Add(0x12);
        hotkeys.TrackPushToTalk('Q', true);
        hotkeys.TrackPushToTalk(0xA0, false);  // Extra Shift.
        hotkeys.TrackPushToTalk(0xA2, false);  // Right Ctrl still down.
        Assert.Equal([true], raised);
        hotkeys.TrackPushToTalk('Q', false);
        hotkeys.TrackPushToTalk(0xA3, false);
        Assert.Equal([true, false], raised);
    }

    [Theory]
    [InlineData(0x11)]
    [InlineData(0x51)]
    public void Watchdog_mutes_once_when_a_keyup_is_missed(int missing)
    {
        using var settings = new SettingsManager();
        settings.Current.HotkeyPushToTalk = "Ctrl+Q";
        var held = new HashSet<int> { 0x11, 'Q' };
        using var hotkeys = new HotkeyService(settings, held.Contains);
        var raised = new List<bool>();
        hotkeys.PushToTalkChanged += (value, _) => raised.Add(value);
        hotkeys.TrackPushToTalk('Q', true);
        hotkeys.ResetStuckPushToTalk();
        Assert.Equal([true], raised);
        held.Remove(missing);
        hotkeys.ResetStuckPushToTalk();
        hotkeys.ResetStuckPushToTalk();
        Assert.Equal([true, false], raised);
    }

    [Fact]
    public void Rebinding_suspending_or_disposing_closes_the_held_microphone()
    {
        using var settings = new SettingsManager();
        settings.Current.HotkeyPushToTalk = "Q";
        var hotkeys = new HotkeyService(settings, _ => false);
        var raised = new List<bool>();
        hotkeys.PushToTalkChanged += (value, _) => raised.Add(value);
        hotkeys.TrackPushToTalk('Q', true);
        settings.Current.HotkeyPushToTalk = "R";
        settings.NotifyChanged("hotkeys");
        hotkeys.TrackPushToTalk('Q', false);
        hotkeys.TrackPushToTalk('R', true);
        hotkeys.Suspended = true;
        hotkeys.TrackPushToTalk('R', true);
        hotkeys.Suspended = false;
        hotkeys.TrackPushToTalk('R', true);
        hotkeys.Dispose();
        hotkeys.TrackPushToTalk('R', true);
        Assert.Equal([true, false, true, false, true, false], raised);
    }

    [Fact]
    public void Disposed_hotkeys_do_not_dispatch_new_actions()
    {
        var hotkeys = new HotkeyService(new SettingsManager());
        hotkeys.Dispose();
        var result = typeof(HotkeyService).GetMethod("TryFire", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(hotkeys, [0x79u]);
        Assert.Equal(false, result);
    }
}
