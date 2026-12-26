using System.Diagnostics;

namespace AgenteMultimidia.Core.Models;

/// <summary>
/// Marcas de tempo de uma janela de áudio, da captura à resposta do Holyrics, todas no mesmo relógio monotônico
/// (<see cref="Stopwatch.GetTimestamp"/>). Continua preenchido quando o envio falha.
/// </summary>
public sealed class WindowTrace(long capturedAt, long? asrReturnedAt = null)
{
    /// <summary>Instante em que a janela foi copiada da captura, ou seja, o fim do áudio analisado.</summary>
    public long CapturedAt { get; } = capturedAt;
    public long? AsrReturnedAt { get; } = asrReturnedAt;
    public long? DecidedAt { get; private set; }
    public long? SendStartedAt { get; private set; }

    /// <summary>Resposta HTTP do Holyrics. Não mede quando o telão de fato mudou.</summary>
    public long? SendFinishedAt { get; private set; }
    public bool SendFailed { get; private set; }
    public AlignmentDecision? Decision { get; private set; }

    public void MarkDecision(AlignmentDecision decision)
    {
        Decision = decision;
        DecidedAt = Stopwatch.GetTimestamp();
    }

    public void MarkSendStarted() => SendStartedAt = Stopwatch.GetTimestamp();

    public void MarkSendFinished(bool failed)
    {
        SendFinishedAt = Stopwatch.GetTimestamp();
        SendFailed = failed;
    }

    public double? MillisecondsSinceCapture(long? mark) =>
        mark is { } value ? Math.Round(Stopwatch.GetElapsedTime(CapturedAt, value).TotalMilliseconds, 1) : null;
}
