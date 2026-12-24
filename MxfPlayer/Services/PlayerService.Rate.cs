using System.Diagnostics;

namespace MxfPlayer.Services;

public enum RateChangeMode { Normal, Shuttle }

public partial class PlayerService
{
    private bool IsCurrentRate(int? version) =>
        !_disposed && (!version.HasValue || version.Value == Volatile.Read(ref _rateVersion));

    internal Task ChangePlaybackRateAsync(int rate, RateChangeMode mode, bool play)
    {
        int version = Interlocked.Increment(ref _rateVersion);
        return Task.Run(() => ApplyRateAsync(rate, mode, play, version));
    }

    private async Task ApplyRateAsync(int rate, RateChangeMode mode, bool play, int version)
    {
        var clock = Stopwatch.StartNew();
        bool bufferForward = mode == RateChangeMode.Normal && play && rate > 1;
        long frame;
        double fps;
        lock (_presentationGate)
        {
            if (!IsCurrentRate(version)) return;
            if (rate == 0)
            {
                PauseCore();
                SetVideoRateCore(1f);
                return;
            }

            if (_isVideoPlaying && (bufferForward || !play))
                PauseCore();
            SetVideoRateCore(rate, updateAudio: false);
            frame = CurrentFrameIndex;
            fps = _audioFps;
            if (_isVideoPlaying)
                SetAudioRateCore(rate, waitForBuffer: false, continuousForward: mode == RateChangeMode.Shuttle && rate > 0);
            else if (play && !bufferForward)
                ResumeAudioCore(0, waitForPreviousCache: false);
            else if (rate < 0 || !CanReuseForwardAudioCache(frame, rate))
                StartAudioCacheFromFrame(frame, fps, rate, keepPlaying: false, waitForPreviousCache: false);

            EnsureVideoDecoderNearCurrentFrameCore(false);
        }

        if (mode == RateChangeMode.Shuttle || rate == 1 || !IsCurrentRate(version)) return;

        // Let rendering, pause and subsequent rate changes proceed while buffers fill.
        int timeoutMs = rate < 0 ? 4000 : rate >= 4 ? 500 : 300;
        int frames = rate < 0 ? GetReverseStartupVideoBufferFramesForRate(rate)
                              : GetStartupVideoBufferFramesForRate(rate);
        var video = WaitForVideoBufferForRateAsync(frame, rate, frames, timeoutMs, version);
        var audio = Task.Run(() => WaitForAudioBuffer(frame, fps, rate, timeoutMs, rateVersion: version));
        await Task.WhenAll(video, audio).ConfigureAwait(false);
        if (!IsCurrentRate(version)) return;
        bool ready = video.Result && audio.Result;
        if (bufferForward)
        {
            lock (_presentationGate)
            {
                if (!IsCurrentRate(version)) return;
                ResumeAudioCore(ready ? timeoutMs : 1, waitForPreviousCache: false);
            }
        }
        if (PlaybackDiagnostics.Enabled)
            Debug.WriteLine($"[RateChange] rate={rate} pausedForBuffer={bufferForward} bufferReady={ready} elapsedMs={clock.ElapsedMilliseconds}");
    }
}
