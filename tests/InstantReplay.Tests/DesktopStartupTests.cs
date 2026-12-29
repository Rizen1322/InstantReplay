using System.Xml.Linq;
using Aura.Core.SystemIntegration;
using Xunit;

namespace InstantReplay.Tests;

public sealed class DesktopStartupTests
{
    private const string First = "S-1-5-21-10";
    private const string Second = "S-1-5-21-20";
    private const string Exe = @"C:\Program Files\Aura\app\Aura.exe";

    internal sealed class Store : IStartupTaskStore
    {
        public readonly Dictionary<string, string> Tasks = [];
        public bool IgnoreWrites;
        public string Read(string name) => Tasks.GetValueOrDefault(name, "");
        public void Register(string name, string xml) { if (!IgnoreWrites) Tasks[name] = xml; }
        public void Delete(string name) { if (!IgnoreWrites) Tasks.Remove(name); }
    }

    [Fact]
    public void Two_users_can_enable_and_disable_independently()
    {
        var store = new Store();
        store.Tasks["Aura"] = StartupTaskPolicy.Definition(First, Exe).Replace("--autostart", "--minimized");
        Assert.False(StartupTaskPolicy.Apply(store, Second, Exe, true, id => id == Second));
        Assert.Contains("Aura", store.Tasks.Keys);
        Assert.True(StartupTaskPolicy.Apply(store, First, Exe, true, id => id == First));
        Assert.DoesNotContain("Aura", store.Tasks.Keys);
        Assert.Equal(2, store.Tasks.Count);
        StartupTaskPolicy.Apply(store, First, Exe, false, id => id == First);
        Assert.True(StartupTaskPolicy.IsEnabled(store, Second, Exe, id => id == Second));
        Assert.False(StartupTaskPolicy.IsEnabled(store, First, Exe, id => id == First));
    }

    [Theory]
    [InlineData("Principal")]
    [InlineData("LogonTrigger")]
    public void An_identical_command_owned_by_another_user_is_never_replaced_or_deleted(string element)
    {
        var store = new Store();
        var doc = XElement.Parse(StartupTaskPolicy.Definition(First, Exe));
        XNamespace ns = doc.Name.Namespace;
        doc.Descendants(ns + element).Single().Element(ns + "UserId")!.Value = Second;
        string name = StartupTaskPolicy.Name(First);
        store.Tasks[name] = doc.ToString();
        Assert.False(StartupTaskPolicy.IsEnabled(store, First, Exe, id => id == First));
        foreach (bool wanted in new[] { true, false })
            Assert.Throws<InvalidOperationException>(() => StartupTaskPolicy.Apply(store, First, Exe, wanted, id => id == First));
        Assert.Equal(doc.ToString(), store.Tasks[name]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Ignored_scheduler_writes_fail_verification_and_preserve_legacy(bool enable)
    {
        var store = new Store { IgnoreWrites = true };
        store.Tasks["Aura"] = StartupTaskPolicy.Definition(First, Exe);
        if (!enable) store.Tasks[StartupTaskPolicy.Name(First)] = StartupTaskPolicy.Definition(First, Exe);
        Assert.Throws<InvalidOperationException>(() => StartupTaskPolicy.Apply(store, First, Exe, enable, id => id == First));
        Assert.Contains("Aura", store.Tasks.Keys);
        store.IgnoreWrites = false;
        StartupTaskPolicy.Apply(store, First, Exe, enable, id => id == First);
        Assert.Equal(enable, StartupTaskPolicy.IsEnabled(store, First, Exe, id => id == First));
    }
}
