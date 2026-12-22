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

        public float MoveBackForward()
        {
            if (CurrentRate > 0) CurrentRate = -1.0f;
            else CurrentRate *= 2;
            if (CurrentRate < -16f) CurrentRate = -1.0f;

            //_meterTimer.Start();

            return CurrentRate;
        }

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

            await Task.CompletedTask;
        }

        public async Task PlayNormal(int audioBufferTimeoutMs = 3000)
        {
            CurrentRate = 1.0f;
            _player.SetVideoRate(CurrentRate);
            _player.ResumeAudio(audioBufferTimeoutMs);

            _meterTimer.Start();

            await Task.CompletedTask;
        }

        public void Pause()
        {
            _player.Pause();
            _meterTimer.Stop();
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

        public float MoveFastForward()
        {
            if (CurrentRate < 0) CurrentRate = 1.0f;
            else CurrentRate *= 2;
            if (CurrentRate > 16.0f) CurrentRate = 1.0f;

            return CurrentRate;
        }

        public void Shuttle(int rate)
        {
            if (rate == 0 || rate < -16 || rate > 16)
                throw new ArgumentOutOfRangeException(nameof(rate));
            CurrentRate = rate;
            _player.SetVideoRate(rate);
            _player.PrepareAudioForRate(rate);
            _player.PrepareVideoBuffer();
            if (!_meterTimer.Enabled)
            {
                _player.ResumeAudio(0);
                _meterTimer.Start();
            }
        }

        public void ResetRate()
        {
            CurrentRate = 1.0f;
            _player.SetVideoRate(1.0f);
            _player.SetAudioRate(1.0f);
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
