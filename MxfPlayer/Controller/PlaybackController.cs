using System;
using System.Threading.Tasks;
using MxfPlayer.Services;

namespace MxfPlayer.Controllers
{
    public class PlaybackController
    {
        private readonly PlayerService _player;
        private readonly System.Windows.Forms.Timer _meterTimer;

  
    
        public float CurrentRate { get; private set; } = 1.0f;
        public event Action? PlaybackStateChanged;
        public PlaybackController(PlayerService player, System.Windows.Forms.Timer meterTimer)
        {
            _player = player;
            _meterTimer = meterTimer;
        }


        public async Task MoveFirst(double fps)
        {
            if (fps <= 0) return;

            _player.SeekVideoByFrame(0);
            _player.SeekAudioByFrame(0, fps, waitForPreviousCache: false);
            await Task.CompletedTask;
        }


        public async Task MoveLast(double fps)
        {
            if (fps <= 0) return;

            long frame = _player.LastFrameIndex;

            _player.SeekVideoByFrame(frame);
            _player.SeekAudioByFrame(frame, fps, waitForPreviousCache: false);

            await Task.CompletedTask;
        }

        public int MoveBackForward() =>
            CurrentRate >= 0 || CurrentRate < -8 ? -1 : (int)CurrentRate * 2;

        public void NegativeLog(double fps)
        {
            if (fps <= 0) return;
            long targetFrame = Math.Max(0, _player.CurrentFrameIndex - 1);
            _player.SeekVideoByFrame(targetFrame);
        }
        public async Task Play(int audioBufferTimeoutMs = 3000)
        {
            _player.SetVideoRate(CurrentRate);
            _player.ResumeAudio(audioBufferTimeoutMs);

            _meterTimer.Start();
            PlaybackStateChanged?.Invoke();

            await Task.CompletedTask;
        }

        public async Task PlayNormal(int audioBufferTimeoutMs = 3000)
        {
            CurrentRate = 1.0f;
            _player.SetVideoRate(CurrentRate);
            _player.ResumeAudio(audioBufferTimeoutMs);

            _meterTimer.Start();
            PlaybackStateChanged?.Invoke();

            await Task.CompletedTask;
        }

        public void Pause()
        {
            _player.Pause();
            _meterTimer.Stop();
            PlaybackStateChanged?.Invoke();
        }



        public void SeekByTimelineValue(int value, int maxValue, double fps)
        {
            if (maxValue <= 0) return;
            if (fps <= 0) fps = _player.CurrentFps;

            long length = _player.LengthMs;
            if (length <= 0) return;

            long totalFrames = PlayerService.FrameFromTimeMs(length, fps);
            long targetFrame = value * totalFrames / maxValue;

            if (targetFrame < 0) targetFrame = 0;
            if (targetFrame > totalFrames) targetFrame = totalFrames;

            _player.SeekVideoByFrame(targetFrame);
            _player.SeekAudioByFrame(targetFrame, fps, waitForPreviousCache: false);
        }

        public async Task Jump(int seconds, double fps)
        {
            if (fps <= 0) fps = _player.CurrentFps;

            long length = _player.LengthMs;
            long currentFrame = PlayerService.FrameFromTimeMs(_player.CurrentTimeMs, fps);
            long jumpFrames = (long)Math.Round(seconds * fps);
            long targetFrame = Math.Max(0, currentFrame + jumpFrames);
            long totalFrames = PlayerService.FrameFromTimeMs(length, fps);

            if (length > 0 && targetFrame > totalFrames)
                targetFrame = totalFrames;

            _player.SeekVideoByFrame(targetFrame);
            _player.SeekAudioByFrame(targetFrame, fps);

            await Task.CompletedTask;
        }

        public int MoveFastForward() =>
            CurrentRate <= 0 || CurrentRate > 8 ? 1 : (int)CurrentRate * 2;

        private Task _rateTask = Task.CompletedTask;
        public bool IsSwitchingRate => !_rateTask.IsCompleted;

        public Task ChangePlaybackRateAsync(int rate, RateChangeMode mode)
        {
            if (rate < -16 || rate > 16 || (rate == 0 && mode != RateChangeMode.Shuttle))
                throw new ArgumentOutOfRangeException(nameof(rate));

            // The timer tracks playback intent even while forward buffering pauses the engine.
            bool play = mode == RateChangeMode.Shuttle ? rate != 0 : _meterTimer.Enabled;
            CurrentRate = rate == 0 ? 1 : rate;
            _meterTimer.Enabled = play;
            var change = _player.ChangePlaybackRateAsync(rate, mode, play);
            // Reverse playback needs UI updates while its startup buffers fill.
            _rateTask = mode == RateChangeMode.Normal && rate < 0 ? Task.CompletedTask : change;
            PlaybackStateChanged?.Invoke();
            return change;
        }

        public async Task PositiveLog(double fps)
        {
            if (fps <= 0) fps = _player.CurrentFps;
            long targetFrame = Math.Min(_player.LastFrameIndex, _player.CurrentFrameIndex + 1);
            _player.SeekVideoByFrame(targetFrame);
            await Task.CompletedTask;
        }

        public long GetCurrentTime() => _player.CurrentTimeMs;
        public long GetLength() => _player.LengthMs;
        public int GetTimelineValue(int maxValue) => (int)(GetLength() > 0 ? GetCurrentTime() * maxValue / GetLength() : 0);
    }
}
