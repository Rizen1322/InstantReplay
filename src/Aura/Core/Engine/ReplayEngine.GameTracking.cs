using Vortice.MediaFoundation;
using Aura.Core.Audio;
using Aura.Core.Buffering;
using Aura.Core.Capture;
using Aura.Core.Encoding;
using Aura.Core.GameDetection;
using Aura.Core.Logging;
using Aura.Core.Saving;
using Aura.Core.Settings;
using Aura.Core.Storage;

namespace Aura.Core.Engine;

/// <summary>
/// Часть <see cref="ReplayEngine"/>. Какая игра была на экране, пока копился буфер: по ней называется клип,
/// и по ней же конвейер выбирает подходящий способ захвата для OpenGL-игр.
///
/// Движок разнесён по файлам по смыслу, без изменения поведения: те же поля, те же
/// замки, те же методы. Раньше это был один файл на 2200 строк, где сохранение,
/// диагностика и восстановление захвата шли вперемешку.
/// </summary>
public sealed partial class ReplayEngine
{
    // ---------------- Какая игра была в буфере ----------------

    /// <summary>
    /// Игра берётся не в момент нажатия хоткея, а по тому, что было на экране,
    /// ПОКА КОПИЛСЯ БУФЕР. Иначе достаточно свернуться в Discord, вспомнить про
    /// момент и нажать — и трёхминутный клип из игры уезжает в папку «Discord».
    /// Метки и границы снимка заданы в одной шкале QPC, по 100 нс за тик.
    /// </summary>
    private readonly ClipGameHistory _gameHistory = new();
    private System.Threading.Timer? _gameTimer;

    private GameCaptureTarget? RefreshCaptureTarget()
    {
        lock (_captureTargetSync)
        {
            GameCaptureTarget? selected = null;
            try
            {
                var settings = _settings.Current;
                selected = ForegroundGameWindowProbe.TrySelect(
                    MonitorLayout.Resolve(settings.MonitorIndex, settings.MonitorDeviceId),
                    _lastVerifiedCaptureTarget);
            }
            catch (InvalidOperationException) { } // Disconnected monitor must not select a different game's window.
            if (selected is GameCaptureTarget target)
                _lastVerifiedCaptureTarget = target;
            _gameCaptureRecovery.ObserveTarget(selected);
            return selected;
        }
    }

    private GameCaptureTarget? ActiveCaptureTarget()
    {
        lock (_captureTargetSync) return _activeCaptureTarget;
    }

    /// <summary>Процесс OpenGL-игры, ради которой запись ушла с WGC (PID и время запуска).</summary>
    private (int Pid, long Start) _openGlGame;

    /// <summary>С этой игрой WGC не берём; вернёмся к нему, когда её процесс завершится.</summary>
    private void AvoidWgcFor(in GameCaptureTarget game)
    {
        _openGlGame = (game.ProcessId, game.ProcessStartTicks);
        _gameCaptureRecovery.AvoidWgc = true;
    }

    private void StartGameTracker(bool preserveHistory = false)
    {
        if (!preserveHistory) _gameHistory.Clear();
        _gameTimer?.Dispose();
        _gameTimer = new System.Threading.Timer(_ =>
        {
            if (!_pipelineOpen || _stopRequested) return;
            try
            {
                GameCaptureTarget? foregroundTarget = RefreshCaptureTarget();
                // DDA могла уже работать после сбоя WGC или из-за предыдущей игры.
                // Запоминаем и новую игру, чтобы Alt-Tab не вернул WGC преждевременно.
                bool avoidWgcForForeground = !_captureBackendForced &&
                    _preferredCaptureBackend == CaptureBackend.Wgc &&
                    _captureBackend is CaptureBackend.Wgc or CaptureBackend.DesktopDuplication &&
                    OpenGlProcessProbe.UsesOpenGl(foregroundTarget);
                if (avoidWgcForForeground && foregroundTarget is GameCaptureTarget openGlGame)
                    AvoidWgcFor(openGlGame);

                // Игра, ради которой ушли с WGC, закрыта — возвращаемся на обычный для
                // Windows 11 способ. Свёрнутая игра жива, на Alt-Tab ничего не меняется.
                if (_gameCaptureRecovery.AvoidWgc &&   // без этого процессы незачем и опрашивать
                    CaptureBackendPolicy.ShouldReturnToWgc(
                        _captureBackend, _preferredCaptureBackend, _captureBackendForced,
                        _gameCaptureRecovery.AvoidWgc,
                        gameAlive: OpenGlProcessProbe.IsAlive(_openGlGame.Pid, _openGlGame.Start),
                        foregroundUsesOpenGl: avoidWgcForForeground) &&
                    TryBeginCaptureRecovery())
                {
                    _gameCaptureRecovery.AvoidWgc = false;
                    RequestCaptureRestart(
                        new CaptureRecoveryDecision(CaptureBackend.Wgc,
                                                    0, TimeSpan.Zero, CaptureEpisode.Empty),
                        "OpenGL-игра закрыта: возвращаю захват через WGC",
                        CaptureFailureKind.BackendUnavailable,
                        Interlocked.Read(ref _captureGeneration));
                    return;
                }
                CaptureBackendTargetSelection targetSelection =
                    CaptureBackendPolicy.SelectForForeground(
                        _captureBackend,
                        ActiveCaptureTarget(),
                        foregroundTarget,
                        _captureBackendForced,
                        _gameCaptureRecovery.Episode,
                        avoidWgcForForeground);
                if (targetSelection.RestartRequired)
                    RequestProactiveCaptureTransition(targetSelection);

                if (!targetSelection.RestartRequired && _captureBackend != _preferredCaptureBackend &&
                    DateTime.UtcNow - _pipeline.StartedUtc >= TimeSpan.FromMinutes(1) &&
                    TryBeginCaptureRecovery())
                {
                    if (_gameCaptureRecovery.TryReturnToPreferred(_captureBackend, DateTimeOffset.UtcNow, out var preferred))
                    {
                        RequestCaptureRestart(preferred, "Карантин источника закончился: возвращаю обычный захват",
                            CaptureFailureKind.BackendUnavailable, Interlocked.Read(ref _captureGeneration));
                        return;
                    }
                    FinishCaptureRecovery();
                }

                string game = GameDetector.DetectForegroundGame();
                _gameHistory.Observe(NowTicks(), game, _videoBuffer.MaxDurationTicks);
            }
            catch (Exception ex)
            {
                // Молчание здесь означает клип, уехавший в папку не той игры,
                // и никаких следов, почему так вышло. Раз в 2 секунды — не спамим:
                // повторы схлопывает сам логгер.
                Log.Warn("Engine", $"Не удалось определить игру на экране: {ex.Message}");
            }
        }, null, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    private void RequestProactiveCaptureTransition(
        in CaptureBackendTargetSelection selection)
    {
        if (selection.Target is not GameCaptureTarget target ||
            _gameCaptureRecovery.Episode.Align(target).IsQuarantined(selection.Backend) ||
            !_pipelineOpen || _stopRequested ||
            !TryBeginCaptureRecovery())
        {
            return;
        }

        long generation = Interlocked.Read(ref _captureGeneration);
        var decision = new CaptureRecoveryDecision(
            selection.Backend,
            target.Revision,
            TimeSpan.Zero,
            _gameCaptureRecovery.Episode.Align(target));
        RequestCaptureRestart(
            decision,
            (selection.Backend == CaptureBackend.DesktopDuplication
                ? $"OpenGL-игра {target.ExecutableName} на весь экран: с WGC в ней пропадает курсор"
                : "обнаружен Minecraft fullscreen") + $": PID {target.ProcessId}, revision {target.Revision}",
            CaptureFailureKind.BackendUnavailable,
            generation);
    }

    private string GameForClip(long start, long end) =>
        _gameHistory.ForClip(start, end) ?? GameDetector.DetectForegroundGame();
}
