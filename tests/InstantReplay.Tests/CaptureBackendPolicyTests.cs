using Aura.Core.Capture;
using Xunit;

namespace InstantReplay.Tests;

public sealed class CaptureBackendPolicyTests
{
    [Fact]
    public void Verified_minecraft_java_target_selects_opengl_immediately()
    {
        CaptureBackendTargetSelection selection = CaptureBackendPolicy.SelectForForeground(
            CaptureBackend.Wgc,
            activeTarget: null,
            foregroundTarget: Target("javaw", "Minecraft", revision: 4),
            forcedBackend: false);

        Assert.True(selection.RestartRequired);
        Assert.Equal(CaptureBackend.MinecraftOpenGl, selection.Backend);
        Assert.Equal(4, selection.Target?.Revision);
    }

    [Fact]
    public void OpenGl_game_moves_monitor_capture_off_wgc_once()
    {
        GameCaptureTarget zomboid = Target("ProjectZomboid64", "Project Zomboid", revision: 3);

        var fromWgc = CaptureBackendPolicy.SelectForForeground(
            CaptureBackend.Wgc, activeTarget: null, zomboid, forcedBackend: false, foregroundUsesOpenGl: true);
        Assert.True(fromWgc.RestartRequired);
        Assert.Equal(CaptureBackend.DesktopDuplication, fromWgc.Backend);

        // Уже на дупликации — больше ничего не пересобираем, в том числе после выхода из игры
        var onDda = CaptureBackendPolicy.SelectForForeground(
            CaptureBackend.DesktopDuplication, activeTarget: null, zomboid, forcedBackend: false, foregroundUsesOpenGl: true);
        Assert.False(onDda.RestartRequired);

        // Принудительный выбор и Minecraft со своим хуком сильнее
        Assert.False(CaptureBackendPolicy.SelectForForeground(
            CaptureBackend.Wgc, null, zomboid, forcedBackend: true, foregroundUsesOpenGl: true).RestartRequired);
        Assert.Equal(CaptureBackend.MinecraftOpenGl, CaptureBackendPolicy.SelectForForeground(
            CaptureBackend.Wgc, null, Target("javaw", "Minecraft", revision: 1), false, foregroundUsesOpenGl: true).Backend);
    }

    [Theory]
    [InlineData("hl", "opengl32.dll", "sw.dll", false)]
    [InlineData("hl", "opengl32.dll", "gameoverlayrenderer.dll", false)]
    [InlineData("hl", "hw.dll", "client.dll", false)]
    [InlineData("other", "hw.dll", "opengl32.dll", false)]
    [InlineData("cstrike.exe", "hw.dll", "opengl32.dll", true)]
    [InlineData("tf_win64", "opengl32.dll", "d3d9.dll", false)]
    [InlineData("TF_WIN64.EXE", "opengl32.dll", "glew32.dll", false)]
    [InlineData("tf_win64", "opengl32.dll", "shaderapidx9.dll", false)]
    [InlineData("game", "opengl32.dll", "nvoglv64.dll", false)]
    [InlineData("game", "opengl32.dll", "vulkan-1.dll", false)]
    [InlineData("game", "OpenGL32.dll", "GLEW32.DLL", true)]
    [InlineData("javaw", "OpenGL32.dll", "lwjgl_opengl.dll", true)]
    [InlineData("ProjectZomboid64.exe", "OpenGL32.dll", "kernel32.dll", true)]
    [InlineData("ProjectZomboid64", "kernel32.dll", "user32.dll", false)]
    public void OpenGl_workaround_requires_corroborating_evidence(string exe, string first, string second, bool expected)
    {
        Assert.Equal(expected, CaptureBackendPolicy.OpenGlEvidence(exe, [first, second]) is not null);
    }

    [Fact]
    public void Fullscreen_goldsrc_selects_dda_without_glew_and_reuses_it()
    {
        var game = Target("HL.EXE", "Half-Life", revision: 1);
        bool workaround = CaptureBackendPolicy.OpenGlEvidence(game.ExecutableName,
            ["HW.DLL", "OpenGL32.dll", "gameoverlayrenderer.dll"]) is not null;
        var initial = CaptureBackendPolicy.SelectInitial(26100, null);
        var capture = CaptureBackendPolicy.SelectForForeground(initial.Backend, null, game,
            initial.Forced, foregroundUsesOpenGl: workaround);
        Assert.Equal(CaptureBackend.DesktopDuplication, capture.Backend);
        Assert.True(capture.RestartRequired);
        Assert.False(CaptureBackendPolicy.SelectForForeground(capture.Backend, null, game,
            initial.Forced, foregroundUsesOpenGl: workaround).RestartRequired);
        Assert.NotNull(CaptureBackendPolicy.OpenGlEvidence("renamed", ["hw.dll", "client.dll", "opengl32.dll"]));
    }

    [Fact]
    public void Source_renderer_takes_precedence_over_overlay_libraries()
    {
        Assert.Null(CaptureBackendPolicy.OpenGlEvidence("hl2", ["shaderapidx9.dll", "opengl32.dll", "glew32.dll"]));
        Assert.Null(CaptureBackendPolicy.OpenGlEvidence("hl", ["sw.dll", "opengl32.dll", "glew32.dll"]));
    }

    [Theory]
    // игра закрыта, на экране не OpenGL — возвращаемся
    [InlineData(CaptureBackend.DesktopDuplication, CaptureBackend.Wgc, false, true, false, false, true)]
    // игра жива (свёрнута по Alt-Tab) — остаёмся
    [InlineData(CaptureBackend.DesktopDuplication, CaptureBackend.Wgc, false, true, true, false, false)]
    // закрыта, но на экране уже другая OpenGL-игра — остаёмся
    [InlineData(CaptureBackend.DesktopDuplication, CaptureBackend.Wgc, false, true, false, true, false)]
    // Windows 10: дупликация и есть обычный способ
    [InlineData(CaptureBackend.DesktopDuplication, CaptureBackend.DesktopDuplication, false, true, false, false, false)]
    // с WGC не уходили или способ задан принудительно
    [InlineData(CaptureBackend.DesktopDuplication, CaptureBackend.Wgc, false, false, false, false, false)]
    [InlineData(CaptureBackend.DesktopDuplication, CaptureBackend.Wgc, true, true, false, false, false)]
    public void Wgc_returns_only_after_the_opengl_game_exits(
        CaptureBackend active, CaptureBackend preferred, bool forced,
        bool avoiding, bool gameAlive, bool foregroundOpenGl, bool expected) =>
        Assert.Equal(expected, CaptureBackendPolicy.ShouldReturnToWgc(
            active, preferred, forced, avoiding, gameAlive, foregroundOpenGl));

    [Theory]
    [InlineData("cs2", "Counter-Strike 2")]
    [InlineData("javaw", "Desktop")]
    [InlineData("notepad", "Minecraft")]
    public void Non_minecraft_targets_never_select_injected_capture(
        string executable, string game)
    {
        CaptureBackendTargetSelection selection = CaptureBackendPolicy.SelectForForeground(
            CaptureBackend.Wgc,
            activeTarget: null,
            foregroundTarget: Target(executable, game, revision: 2),
            forcedBackend: false);

        Assert.False(selection.RestartRequired);
        Assert.Equal(CaptureBackend.Wgc, selection.Backend);
        Assert.Null(selection.Target);
    }

    [Fact]
    public void Alt_tab_keeps_live_minecraft_provider_without_restart()
    {
        GameCaptureTarget active = Target("javaw", "Minecraft", revision: 7);

        CaptureBackendTargetSelection selection = CaptureBackendPolicy.SelectForForeground(
            CaptureBackend.MinecraftOpenGl,
            active,
            foregroundTarget: null,
            forcedBackend: false);

        Assert.False(selection.RestartRequired);
        Assert.Equal(CaptureBackend.MinecraftOpenGl, selection.Backend);
        Assert.Equal(active, selection.Target);
    }

    [Fact]
    public void Replacement_minecraft_process_requires_a_new_hybrid_episode()
    {
        GameCaptureTarget active = Target("javaw", "Minecraft", revision: 7);
        GameCaptureTarget replacement = Target("javaw", "Minecraft", revision: 8) with
        {
            Hwnd = (nint)99,
            ProcessId = 902,
            ProcessStartTicks = 88_000
        };

        CaptureBackendTargetSelection selection = CaptureBackendPolicy.SelectForForeground(
            CaptureBackend.MinecraftOpenGl,
            active,
            replacement,
            forcedBackend: false);

        Assert.True(selection.RestartRequired);
        Assert.Equal(replacement, selection.Target);
    }

    [Fact]
    public void Diagnostic_monitor_override_disables_injected_capture()
    {
        CaptureBackendTargetSelection selection = CaptureBackendPolicy.SelectForForeground(
            CaptureBackend.Wgc,
            activeTarget: null,
            foregroundTarget: Target("javaw", "Minecraft", revision: 4),
            forcedBackend: true);

        Assert.False(selection.RestartRequired);
        Assert.Equal(CaptureBackend.Wgc, selection.Backend);
    }

    [Fact]
    public void Failed_minecraft_hook_leaves_desktop_duplication_active()
    {
        var target = Target("javaw", "Minecraft", revision: 4);
        var episode = CaptureEpisode.ForTarget(target).Quarantine(CaptureBackend.MinecraftOpenGl);
        var selection = CaptureBackendPolicy.SelectForForeground(CaptureBackend.DesktopDuplication,
            null, target, false, episode);
        Assert.False(selection.RestartRequired);
        Assert.Equal(CaptureBackend.DesktopDuplication, selection.Backend);
    }

    [Theory]
    [InlineData(22000)]
    [InlineData(22621)]
    [InlineData(26100)]
    public void Windows11DefaultsToWgc(int build)
    {
        Assert.Equal(
            new CaptureBackendSelection(CaptureBackend.Wgc, Forced: false),
            CaptureBackendPolicy.SelectInitial(build, diagnosticOverride: null));
    }

    [Fact]
    public void Windows10DefaultsToDesktopDuplication()
    {
        Assert.Equal(
            new CaptureBackendSelection(CaptureBackend.DesktopDuplication, Forced: false),
            CaptureBackendPolicy.SelectInitial(19045, diagnosticOverride: null));
    }

    [Theory]
    [InlineData("wgc", CaptureBackend.Wgc)]
    [InlineData(" WGC ", CaptureBackend.Wgc)]
    [InlineData("dda", CaptureBackend.DesktopDuplication)]
    [InlineData(" DDA ", CaptureBackend.DesktopDuplication)]
    public void DiagnosticOverrideForcesBackend(string value, CaptureBackend expected)
    {
        Assert.Equal(
            new CaptureBackendSelection(expected, Forced: true),
            CaptureBackendPolicy.SelectInitial(22621, value));
    }

    [Fact]
    public void InvalidDiagnosticOverrideDoesNotOverrideWindowsDefault()
    {
        Assert.Equal(
            new CaptureBackendSelection(CaptureBackend.Wgc, Forced: false),
            CaptureBackendPolicy.SelectInitial(22621, "broken"));
    }

    [Theory]
    [InlineData(CaptureBackend.Wgc, CaptureBackend.DesktopDuplication)]
    [InlineData(CaptureBackend.DesktopDuplication, CaptureBackend.Wgc)]
    public void AlternativeReturnsOtherBackend(CaptureBackend current, CaptureBackend expected)
    {
        Assert.Equal(expected, CaptureBackendPolicy.Alternative(current));
    }

    [Fact]
    public void Hybrid_backend_is_not_part_of_monitor_fallback_pair() =>
        Assert.Throws<ArgumentException>(() =>
            CaptureBackendPolicy.Alternative(CaptureBackend.MinecraftOpenGl));

    private static GameCaptureTarget Target(string executable, string game, long revision) => new(
        Hwnd: (nint)42,
        ProcessId: 501,
        ProcessStartTicks: 77_000,
        ExecutableName: executable,
        GameName: game,
        MonitorIndex: 0,
        ClientBounds: new PixelRect(0, 0, 1920, 1080),
        MonitorBounds: new PixelRect(0, 0, 1920, 1080),
        Revision: revision);
}
