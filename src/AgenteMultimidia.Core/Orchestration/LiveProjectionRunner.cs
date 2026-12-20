using AgenteMultimidia.Core.Abstractions;
using AgenteMultimidia.Core.Alignment;
using AgenteMultimidia.Core.Models;

namespace AgenteMultimidia.Core.Orchestration;

public sealed class LiveProjectionRunner
{
    private readonly IProjectionController _controller;
    private SlideTrackerOptions _options;

    public LiveProjectionRunner(IProjectionController controller, SlideTrackerOptions? options = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _options = options ?? new SlideTrackerOptions();
    }

    public SlideTracker? Tracker { get; private set; }
    public bool IsPaused { get; private set; }
    public bool IsTextHidden { get; private set; }
    public bool AutoHideInstrumental { get; set; } = true;
    public double InstrumentalHideSeconds { get; set; } = 7.0;
    private double _lastVocalMatchSeconds = -1e9;

    public void UpdateOptions(SlideTrackerOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (Tracker is not null)
        {
            int idx = Tracker.CurrentIndex;
            Tracker = new SlideTracker(Tracker.Song, _options, idx);
        }
    }

    public IReadOnlyList<string> LoadSong(Song song, int startIndex = 0)
    {
        Tracker = new SlideTracker(song, _options, startIndex);
        _lastVocalMatchSeconds = -1e9;
        return TextNormalizer.ExtractUniqueKeyterms(song.Items.Select(s => s.Text));
    }

    public async Task SetTextHiddenAsync(bool hidden, CancellationToken cancellationToken = default)
    {
        if (IsTextHidden == hidden)
        {
            return;
        }

        IsTextHidden = hidden;
        await _controller.SetTextHiddenAsync(hidden, cancellationToken).ConfigureAwait(false);
    }

    public async Task OnSilenceTickAsync(double timestampSeconds, CancellationToken cancellationToken = default)
    {
        if (IsPaused || !AutoHideInstrumental || Tracker is null || IsTextHidden)
        {
            return;
        }

        if (_lastVocalMatchSeconds > -1e8 && (timestampSeconds - _lastVocalMatchSeconds) >= InstrumentalHideSeconds)
        {
            await SetTextHiddenAsync(true, cancellationToken).ConfigureAwait(false);
        }
    }

    public void Pause() => IsPaused = true;

    public void Resume(int? currentIndex = null)
    {
        IsPaused = false;
        if (Tracker is not null)
        {
            Tracker.ResetWindow();
            if (currentIndex.HasValue)
            {
                Tracker.SetCurrentIndex(currentIndex.Value);
            }
        }
    }

    public async Task SyncManualSlideAsync(int index, double? timestampSeconds = null, CancellationToken cancellationToken = default)
    {
        Tracker?.SetCurrentIndex(index, timestampSeconds);
        if (IsTextHidden)
        {
            await SetTextHiddenAsync(false, cancellationToken).ConfigureAwait(false);
        }

        await _controller.GoToIndexAsync(index, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AlignmentDecision?> OnTranscriptAsync(TranscriptChunk chunk, CancellationToken cancellationToken = default)
    {
        if (IsPaused || Tracker is null)
        {
            return null;
        }

        AlignmentDecision decision = Tracker.Update(chunk);

        if (decision.Confidence >= _options.MinConfidence || decision.Action != AlignmentAction.Hold)
        {
            _lastVocalMatchSeconds = chunk.TimestampSeconds;
            if (IsTextHidden)
            {
                await SetTextHiddenAsync(false, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (AutoHideInstrumental && !IsTextHidden && _lastVocalMatchSeconds > -1e8
            && (chunk.TimestampSeconds - _lastVocalMatchSeconds) >= InstrumentalHideSeconds)
        {
            await SetTextHiddenAsync(true, cancellationToken).ConfigureAwait(false);
        }

        if (decision.Action == AlignmentAction.Advance)
        {
            if (decision.TargetIndex == decision.CurrentIndex + 1)
            {
                await _controller.NextSlideAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _controller.GoToIndexAsync(decision.TargetIndex, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (decision.Action == AlignmentAction.Jump)
        {
            await _controller.GoToIndexAsync(decision.TargetIndex, cancellationToken).ConfigureAwait(false);
        }

        return decision;
    }
}
