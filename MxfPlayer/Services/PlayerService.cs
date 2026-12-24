using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Globalization;
using NAudio.Wave;
using FFmpeg.AutoGen;
using System.Linq;
using MxfPlayer.Models;

namespace MxfPlayer.Services
{
    public unsafe partial class PlayerService : IDisposable
    {
        private bool _filterReady = false; 

        private AVFormatContext* _formatContext;
        private Dictionary<int, PointerWrapper<AVCodecContext>> _audioDecoders = new();
        private List<int> _audioStreamIndices = new();
        private readonly object _ffmpegResourceLock = new object();
        private readonly object _audioCacheLock = new object();
   
        private AVFilterGraph* _filterGraph;
        private AVFilterContext** _srcContexts;
        private AVFilterContext* _sinkContext;
        private int _activeAudioTrackCount = 0;

        private const int AV_BUFFERSRC_FLAG_KEEP_REF = 8;
        private const int SwsFastBilinear = 1;
        private WaveOutEvent? _waveOut;
        private BufferedWaveProvider _waveProvider;
        private readonly object _frameAudioLock = new();
        private WaveOutEvent? _frameAudioOut;
        private BufferedWaveProvider? _frameAudioProvider;
        private int _frameAudioSampleRate;
        private MxfAudioProvider? _fileAudioProvider;
        private SlidingPcmAudioProvider? _slidingAudioProvider;
        private double _audioFps = 29.97;
        private int _audioSampleRate = 48000;
        private int _pcmOutputChannels;
        public double CurrentFps => _audioFps > 0 ? _audioFps : 29.97;
        private readonly Dictionary<long, VideoFrameData> _videoFrameCache = new();
        private const long VideoFrameCacheBudgetBytes = 3072L * 1024L * 1024L;
        private const int MinCachedVideoFrames = 96;
        private const int MaxCachedVideoFrames = 600; // Hard cap for decoded frames kept in memory.
        private int _maxCachedVideoFrames = 360;
        private const int VideoPreloadLowWaterFrames = 300; // Refill early enough to absorb short decode/CPU dips.
        private const int VideoPreloadHighWaterFrames = 420; // Keep a deeper forward cushion before throttling decode.
        private const int ForwardVideoCacheTailFrames = 12; // Keep only a short already-played tail so cache favors upcoming frames.
        private const int ReverseVideoDecodeWindowFrames = 300; // Keep reverse decode close to the playhead.
        private const int ReverseVideoPreloadSeconds = 2;
        private const int VideoDecoderRestartGapFrames = 30; // Restart decoder if playback has outrun the cached window.
        private const int VideoDecoderRestartCooldownMs = 300;
        private const double VideoStallResumeBufferSeconds = 0.6;//播放中卡住後先補短 buffer，避免卡住太久。
        private long _currentFrameIndex;
        private long _totalVideoFrames;
        private CancellationTokenSource? _videoCts;
        private Task? _videoDecodeTask;
        private int _videoDecodeGeneration;
        private CancellationTokenSource? _audioCacheCts;
        private Task? _audioCacheTask;
        private CancellationTokenSource? _reverseRateChangeCts;
        private Task? _reverseRateChangeTask;
        private int _reverseRateChangeGeneration;
        private string? _pcmCachePath;
        private int _audioCacheGeneration;
        private float _forwardAudioCacheRate = 1.0f;
        private long _displayedVideoFrameIndex = -1;
        private ReversePlaybackSegment? _reverseSegment;
        private volatile bool _isVideoPlaying;
        private volatile bool _disposed;
        private bool _isPlaybackStalledForVideo;
        private bool _isPlaybackStalledForAudio;
        private bool _waitingForReverseStartup;
        private string? _ffmpegRuntimeError;
        private volatile float _videoRate = 1.0f;
        private readonly Stopwatch _playbackClock = new();
        private readonly Stopwatch _videoStatusLogClock = Stopwatch.StartNew();
        private readonly Stopwatch _videoDecodeRestartClock = Stopwatch.StartNew();
        private readonly Stopwatch _videoDecodePerfClock = Stopwatch.StartNew();
        private long _videoDecodePerfPackets;
        private long _videoDecodePerfReadTicks;
        private long _videoDecodePerfSendPackets;
        private long _videoDecodePerfSendTicks;
        private long _videoDecodePerfReceiveFrames;
        private long _videoDecodePerfDecodedFrames;
        private long _videoDecodePerfReceiveTicks;
        private long _videoDecodePerfFrames;
        private long _videoDecodePerfPrepareTicks;
        private long _videoDecodePerfCacheTicks;
        private long _videoDecodePerfThrottleTicks;
        private long _playbackStartFrame;
        private long _audioClockStartBytes;
        private long _audioClockStartFrame;
        private const int AudioOutputLatencyMs = 350;
        private const int AudioOutputBufferCount = 4;
        private const int AudioStallResumeBufferMs = 1800;
        private const int ReverseAudioCacheWindowMs = 60000;
        private const int ReverseAudioCacheRefreshBehindMs = 5000;
        private const int ReverseAudioMinRefreshBehindMs = 15000;
        private const int ReverseAudioInitialPlaybackMs = 2000;
        private const int ReverseAudioInitialMaxSourceMs = 12000;
        private const int ReverseSegmentFrames = 300;
        private const int ReverseSegmentPreloadFrames = 90;
        private bool _isInterlaced;
        private int _displayUnitsPerFrame = 1;

        private int DisplayUnitsPerFrame => _displayUnitsPerFrame;
        private double DisplayFps => CurrentFps * DisplayUnitsPerFrame;


        private readonly object _lock = new object();
        private readonly object _videoCacheLock = new object();

        public bool[] ChannelMask = new bool[8] { true, true, true, true, true, true, true, true };
        public string CurrentPath { get; private set; } = string.Empty;
        public int CurrentAudioCount { get; private set; }
        public bool IsAudioReady => _waveOut != null && (_fileAudioProvider != null || _slidingAudioProvider != null);
        public bool IsPlaying => _isVideoPlaying;
        public long CurrentFrameIndex => MediaFrameFromDisplayIndex(Interlocked.Read(ref _currentFrameIndex));

        public int GetRequiredVideoBufferFramesForRate(float rate)
        {
            return DisplayFramesToMediaFrames(GetForwardLowWaterDisplayFrames(rate));
        }

        public int GetStartupVideoBufferFramesForRate(float rate)
        {
            double multiplier = Math.Max(1.0, Math.Abs(rate));
            int requestedDisplayFrames = (int)Math.Ceiling(120 * multiplier);
            int maxDisplayFrames = GetMaxCachedVideoFramesForRate(rate);
            int reserveFrames = Math.Max(12, maxDisplayFrames / 4);
            int displayFrames = Math.Clamp(
                Math.Min(requestedDisplayFrames, maxDisplayFrames - reserveFrames),
                30 * DisplayUnitsPerFrame,
                Math.Max(30 * DisplayUnitsPerFrame, maxDisplayFrames));
            return DisplayFramesToMediaFrames(displayFrames);
        }

        public int GetReverseStartupVideoBufferFramesForRate(float rate)
        {
            int maxDisplayFrames = GetMaxCachedVideoFramesForRate(rate);
            int usableWindowFrames = Math.Max(
                3,
                Math.Min(ReverseVideoDecodeWindowFrames * DisplayUnitsPerFrame, maxDisplayFrames) - 4);
            int requestedDisplayFrames = (int)Math.Ceiling(
                DisplayFps * Math.Max(1.0, Math.Abs(rate)) * ReverseVideoPreloadSeconds);
            int displayFrames = Math.Clamp(requestedDisplayFrames, 3, usableWindowFrames);
            return DisplayFramesToMediaFrames(displayFrames);
        }

        private int GetVideoPreloadHighWaterFramesForRate(float rate)
        {
            return DisplayFramesToMediaFrames(GetForwardHighWaterDisplayFrames(rate));
        }

        private int GetForwardLowWaterDisplayFrames(float rate)
        {
            double multiplier = Math.Max(1.0, Math.Abs(rate));
            int requestedFrames = (int)Math.Ceiling(120 * multiplier);
            int maxFrames = GetMaxCachedVideoFramesForRate(rate) * GetForwardPresentationGap();
            int maxLowWater = Math.Max(24, maxFrames * 2 / 3);
            return Math.Clamp(Math.Min(requestedFrames, maxLowWater), 24, Math.Max(24, maxFrames));
        }

        private int GetForwardHighWaterDisplayFrames(float rate)
        {
            double multiplier = Math.Max(1.0, Math.Abs(rate));
            int requestedFrames = (int)Math.Ceiling(300 * multiplier);
            int maxFrames = GetMaxCachedVideoFramesForRate(rate) * GetForwardPresentationGap();
            int tailFrames = ForwardVideoCacheTailFrames * DisplayUnitsPerFrame;
            int reserveFrames = Math.Max(tailFrames + 12, maxFrames / 12);
            int ceiling = Math.Max(60, maxFrames - reserveFrames);
            int lowWater = GetForwardLowWaterDisplayFrames(rate);
            return Math.Clamp(Math.Min(requestedFrames, ceiling), lowWater + 30, Math.Max(lowWater + 30, maxFrames));
        }

        private int GetForwardDecodeWindowDisplayFrames(float rate)
        {
            int maxFrames = GetMaxCachedVideoFramesForRate(rate) * GetForwardPresentationGap();
            int tailFrames = ForwardVideoCacheTailFrames * DisplayUnitsPerFrame;
            int headroom = Math.Max(30, maxFrames / 8);
            return Math.Clamp(
                GetForwardHighWaterDisplayFrames(rate) + headroom,
                GetForwardLowWaterDisplayFrames(rate) + 30,
                Math.Max(GetForwardLowWaterDisplayFrames(rate) + 30, maxFrames - tailFrames));
        }

        private int DisplayFramesToMediaFrames(int displayFrames)
        {
            return Math.Max(1, (int)Math.Ceiling(displayFrames / (double)DisplayUnitsPerFrame));
        }

        private int GetMaxCachedVideoFramesForRate(float rate)
        {
            return Math.Clamp(Volatile.Read(ref _maxCachedVideoFrames), MinCachedVideoFrames, MaxCachedVideoFrames);
        }

        public bool HasVideoBufferForRate(float rate)
        {
            lock (_videoCacheLock)
            {
                if (_videoFrameCache.Count == 0)
                    return false;

                long requiredFrames = GetRequiredVideoBufferFramesForRate(rate) * DisplayUnitsPerFrame;
                long continuousFrame = GetContinuousCachedFrameLimit(_currentFrameIndex, rate >= 0);

                if (rate >= 0)
                    return continuousFrame >= 0 && continuousFrame - _currentFrameIndex >= requiredFrames;

                return continuousFrame >= 0 && _currentFrameIndex - continuousFrame >= requiredFrames;
            }
        }

        private long GetContinuousCachedFrameLimit(long frameIndex, bool forward)
        {
            if (_videoFrameCache.Count == 0)
                return -1;

            long step = forward ? 1 : -1;
            long limit = frameIndex;

            if (!HasPlaybackVideoFrameLocked(limit))
                return -1;

            while (true)
            {
                long next = limit + step;
                if (next < 0 || next >= TotalDisplayUnits)
                    return limit;

                if (!HasPlaybackVideoFrameLocked(next))
                    return limit;

                limit = next;
            }
        }

        private int GetForwardPresentationGap()
        {
            // Strict presentation keeps every decoded display frame at every rate.
            return 1;
        }

        private bool TryGetPlaybackVideoFrameLocked(long targetFrame, out long cachedFrame, out VideoFrameData? frameData)
        {
            for (int offset = 0; offset < GetForwardPresentationGap(); offset++)
            {
                long candidate = targetFrame - offset;
                if (candidate >= 0 && _videoFrameCache.TryGetValue(candidate, out frameData))
                {
                    cachedFrame = candidate;
                    return true;
                }
            }

            cachedFrame = -1;
            frameData = null;
            return false;
        }

        private bool HasPlaybackVideoFrameLocked(long frameIndex)
        {
            if (_videoRate < 0)
                return _videoFrameCache.ContainsKey(frameIndex);
            return TryGetPlaybackVideoFrameLocked(frameIndex, out _, out _);
        }

        public bool HasCurrentVideoFrame
        {
            get
            {
                lock (_videoCacheLock)
                    return _videoFrameCache.ContainsKey(_currentFrameIndex);
            }
        }
        public VideoFrameData? CurrentVideoFrame
        {
            get
            {
                lock (_videoCacheLock)
                    return _videoFrameCache.TryGetValue(_currentFrameIndex, out var frame) ? frame : null;
            }
        }
        public VideoFrameData? CreateCurrentVideoFrameSnapshot() => CreateCurrentVideoFrameSnapshot(out _);
        public VideoFrameData? CreateCurrentVideoFrameSnapshot(out long frameIndex)
        {
            lock (_videoCacheLock)
            {
                frameIndex = _currentFrameIndex;
                return _videoFrameCache.TryGetValue(_currentFrameIndex, out var frame)
                    ? frame.Clone()
                    : null;
            }
        }
        public long GetDisplayFrameIndex()
        {
            lock (_videoCacheLock)
            {
                return _videoFrameCache.ContainsKey(_currentFrameIndex)
                    ? _currentFrameIndex
                    : -1;
            }
        }
        public VideoFrameData? CreateDisplayVideoFrameSnapshot(out long frameIndex)
        {
            lock (_videoCacheLock)
            {
                frameIndex = _currentFrameIndex;
                return _videoFrameCache.TryGetValue(_currentFrameIndex, out var exactFrame)
                    ? exactFrame.Clone()
                    : null;
            }
        }
        public VideoFrameData? GetDisplayVideoFrameReference(out long frameIndex)
        {
            lock (_videoCacheLock)
            {
                frameIndex = _currentFrameIndex;
                if (!_isVideoPlaying)
                {
                    if (!_videoFrameCache.TryGetValue(_currentFrameIndex, out VideoFrameData? pausedFrame))
                        return null;
                    _displayedVideoFrameIndex = _currentFrameIndex;
                    return pausedFrame.Retain();
                }
                if (!TryGetPlaybackVideoFrameLocked(_currentFrameIndex, out long cachedFrame, out VideoFrameData? exactFrame))
                    return null;

                frameIndex = cachedFrame;
                _displayedVideoFrameIndex = cachedFrame;
                return exactFrame!.Retain();
            }
        }

        public void ClearDisplayedVideoFrameReference()
        {
            lock (_videoCacheLock)
                _displayedVideoFrameIndex = -1;
        }
        public long CurrentTimeMs => TimeMsFromFrame(MediaFrameFromDisplayIndex(_currentFrameIndex), _audioFps);
        public long LengthMs => _totalVideoFrames <= 0 ? 0 : TimeMsFromFrame(_totalVideoFrames - 1, _audioFps);
        public long LastFrameIndex => Math.Max(0, _totalVideoFrames - 1);

        private long TotalDisplayUnits => Math.Max(0, _totalVideoFrames * DisplayUnitsPerFrame);

        private long DisplayIndexFromMediaFrame(long frameIndex)
        {
            if (frameIndex < 0) frameIndex = 0;
            return frameIndex * DisplayUnitsPerFrame;
        }

        private long MediaFrameFromDisplayIndex(long displayIndex)
        {
            if (displayIndex < 0) displayIndex = 0;
            return displayIndex / DisplayUnitsPerFrame;
        }

    

        private class PointerWrapper<T> where T : unmanaged { public T* Ptr; }

        private sealed class OneShotPcmAudioProvider : IWaveProvider
        {
            private readonly byte[] _pcmData;
            private int _position;

            public WaveFormat WaveFormat { get; }

            public OneShotPcmAudioProvider(byte[] pcmData, int sampleRate)
            {
                _pcmData = pcmData;
                WaveFormat = new WaveFormat(sampleRate > 0 ? sampleRate : 48000, 16, 2);
            }

            public int Read(byte[] buffer, int offset, int count)
            {
                int available = _pcmData.Length - _position;
                if (available <= 0)
                    return 0;

                int bytesToCopy = Math.Min(count, available);
                Buffer.BlockCopy(_pcmData, _position, buffer, offset, bytesToCopy);
                _position += bytesToCopy;
                return bytesToCopy;
            }
        }

        private sealed unsafe class VideoFilterGraph : IDisposable
        {
            private AVFilterGraph* _graph;
            private AVFilterContext* _source;
            private AVFilterContext* _sink;

            public bool IsReady => _graph != null && _source != null && _sink != null;

            public VideoFilterGraph(
                int width,
                int height,
                AVPixelFormat pixelFormat,
                AVRational timeBase,
                AVRational frameRate,
                AVRational sampleAspectRatio,
                string filterDescription)
            {
                _graph = ffmpeg.avfilter_graph_alloc();
                if (_graph == null)
                    return;

                AVFilter* buffer = ffmpeg.avfilter_get_by_name("buffer");
                AVFilter* bufferSink = ffmpeg.avfilter_get_by_name("buffersink");
                if (buffer == null || bufferSink == null)
                {
                    Dispose();
                    return;
                }

                if (timeBase.num <= 0 || timeBase.den <= 0)
                    timeBase = new AVRational { num = 1, den = 1000 };
                if (frameRate.num <= 0 || frameRate.den <= 0)
                    frameRate = new AVRational { num = 30000, den = 1001 };
                if (sampleAspectRatio.num <= 0 || sampleAspectRatio.den <= 0)
                    sampleAspectRatio = new AVRational { num = 1, den = 1 };

                string arguments =
                    $"video_size={width}x{height}:" +
                    $"pix_fmt={(int)pixelFormat}:" +
                    $"time_base={timeBase.num}/{timeBase.den}:" +
                    $"pixel_aspect={sampleAspectRatio.num}/{sampleAspectRatio.den}:" +
                    $"frame_rate={frameRate.num}/{frameRate.den}";

                AVFilterContext* source = null;
                AVFilterContext* sink = null;
                if (ffmpeg.avfilter_graph_create_filter(&source, buffer, "in", arguments, null, _graph) < 0 ||
                    source == null ||
                    ffmpeg.avfilter_graph_create_filter(&sink, bufferSink, "out", null, null, _graph) < 0 ||
                    sink == null)
                {
                    Dispose();
                    return;
                }

                AVFilterInOut* outputs = null;
                AVFilterInOut* inputs = null;
                try
                {
                    outputs = ffmpeg.avfilter_inout_alloc();
                    inputs = ffmpeg.avfilter_inout_alloc();
                    if (outputs == null || inputs == null) return;
                    outputs->name = ffmpeg.av_strdup("in");
                    inputs->name = ffmpeg.av_strdup("out");
                    if (outputs->name == null || inputs->name == null) return;
                    outputs->filter_ctx = source;
                    inputs->filter_ctx = sink;

                    if (!ConfigureFilterGraph(_graph, filterDescription, &inputs, &outputs, "video"))
                        return;

                    _source = source;
                    _sink = sink;
                }
                finally
                {
                    ffmpeg.avfilter_inout_free(&inputs);
                    ffmpeg.avfilter_inout_free(&outputs);
                    if (!IsReady) Dispose();
                }
            }

            public bool AddFrame(AVFrame* frame)
            {
                return IsReady &&
                    ffmpeg.av_buffersrc_add_frame_flags(_source, frame, (int)AV_BUFFERSRC_FLAG_KEEP_REF) >= 0;
            }

            public bool TryReceiveFrame(AVFrame* frame)
            {
                return IsReady && ffmpeg.av_buffersink_get_frame(_sink, frame) >= 0;
            }

            public void Dispose()
            {
                if (_graph != null)
                {
                    AVFilterGraph* graph = _graph;
                    ffmpeg.avfilter_graph_free(&graph);
                    _graph = null;
                }

                _source = null;
                _sink = null;
            }
        }

        public PlayerService()
        {
            _ = Task.Run(PcmCacheCleanup.CleanOldCaches);
            LoadFFmpegFromConfig();

            _waveProvider = CreateWaveProvider(_audioSampleRate);
        }

        public void ConfigureVideoScan(string scanType)
        {
            _isInterlaced = string.Equals(
                scanType?.Trim(),
                "Interlaced",
                StringComparison.OrdinalIgnoreCase);
            _displayUnitsPerFrame = 1;
        }

        private static int NormalizeSampleRate(int sampleRate)
        {
            return sampleRate > 0 ? sampleRate : 48000;
        }

        private static BufferedWaveProvider CreateWaveProvider(int sampleRate)
        {
            return new BufferedWaveProvider(new WaveFormat(NormalizeSampleRate(sampleRate), 16, 2))
            {
                BufferDuration = TimeSpan.FromMilliseconds(8000),
                DiscardOnBufferOverflow = true
            };
        }

        private void ResetWaveProvider()
        {
            if (_waveProvider.WaveFormat.SampleRate == _audioSampleRate)
            {
                _waveProvider.ClearBuffer();
                return;
            }

            _waveProvider = CreateWaveProvider(_audioSampleRate);
        }

        private void LoadFFmpegFromConfig()
        {
            try
            {
                var config = AppConfigService.Load();
                if (!string.IsNullOrWhiteSpace(config.FFmpegPath))
                    ffmpeg.RootPath = File.Exists(config.FFmpegPath)
                        ? Path.GetDirectoryName(config.FFmpegPath)! : config.FFmpegPath;

                ValidateFFmpegRuntime();
            }
            catch (Exception ex)
            {
                _ffmpegRuntimeError = "FFmpeg 初始化失敗：" + ex.Message;
            }
        }

        private Task StartAudioBridgeCore(string path, int audioCount, long startTimeMs = 0, float rate = 1.0f, double fps = 0, int sampleRate = 48000)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PlayerService));
            if (!string.IsNullOrWhiteSpace(_ffmpegRuntimeError))
                throw new InvalidOperationException(_ffmpegRuntimeError);

            fps = fps > 0 ? fps : CurrentFps;

            LoadForBufferedPlayback(path, audioCount, startTimeMs, rate, fps, sampleRate);
            return WaitForFrameBufferAsync(FrameFromTimeMs(startTimeMs, fps), 3000);
        }

        private void ValidateFFmpegRuntime()
        {
            int avCodecMajor = GetFFmpegMajorVersion(ffmpeg.avcodec_version());
            int avFormatMajor = GetFFmpegMajorVersion(ffmpeg.avformat_version());
            int avUtilMajor = GetFFmpegMajorVersion(ffmpeg.avutil_version());

            if (avCodecMajor < 60 || avFormatMajor < 60 || avUtilMajor < 58)
            {
                _ffmpegRuntimeError =
                    $"FFmpeg 版本太舊，無法播放。目前載入的是 libavcodec {avCodecMajor}, libavformat {avFormatMajor}, libavutil {avUtilMajor}；請改用 FFmpeg 8.x shared/full build，config 的 FFmpegPath 要指到 bin 資料夾。";
            }
        }

        private int GetFFmpegMajorVersion(uint version)
        {
            return (int)(version >> 16);
        }




        private void LoadForBufferedPlayback(string path, int audioCount, long startTimeMs, float rate, double fps, int sampleRate)
        {
            StopAudioBridge();
            CurrentPath = path;
            CurrentAudioCount = audioCount;
            _audioFps = fps > 0 ? fps : CurrentFps;
            _audioSampleRate = NormalizeSampleRate(sampleRate);
            _pcmOutputChannels = Math.Clamp(audioCount, 1, ChannelMask.Length);
            ResetWaveProvider();

            long startFrame = FrameFromTimeMs(startTimeMs, _audioFps);
            _totalVideoFrames = ProbeVideoFrameCount(path, _audioFps);

            lock (_videoCacheLock)
            {
                ClearVideoFrameCacheLocked();
                _currentFrameIndex = DisplayIndexFromMediaFrame(Math.Clamp(startFrame, 0, Math.Max(0, _totalVideoFrames - 1)));
                _playbackStartFrame = _currentFrameIndex;
            }

            SetVideoRate(rate);
            SeekVideoByFrame(startFrame);
            StartAudioCacheFromFrame(startFrame, _audioFps, rate, false);
        }

        private void StartAudioCacheFromFrame(long frameIndex, double fps, float rate, bool keepPlaying,
            bool waitForPreviousCache = true, bool continuousForward = false)
        {
            lock (_audioCacheLock)
            {
                if (string.IsNullOrEmpty(CurrentPath)) return;

                _reverseRateChangeCts?.Cancel();
                _reverseRateChangeGeneration++;

                _audioCacheCts?.Cancel();

                if (waitForPreviousCache)
                    WaitForTaskQuietly(_audioCacheTask, 500);

                _audioCacheCts?.Dispose();
                _audioCacheCts = new CancellationTokenSource();
                _audioCacheGeneration++;

                bool handoff = continuousForward && _outputSource.Source is MxfAudioProvider &&
                    _waveOut?.PlaybackState == PlaybackState.Playing;
                if (!handoff)
                    StopWaveOutForReposition();

                // A superseded pending cache can be retired immediately. The audible
                // cache stays open until the next provider takes over or we stop.
                if (!ReferenceEquals(_fileAudioProvider, _outputSource.Source))
                    _fileAudioProvider?.Dispose();
                _fileAudioProvider = null;
                _slidingAudioProvider = null;
                _reverseSegment = null;

                if (!string.IsNullOrEmpty(_pcmCachePath))
                {
                    PcmCacheCleanup.DeleteAfterWriter(_pcmCachePath, _audioCacheTask);
                    _pcmCachePath = null;
                }

                float effectiveRate = Math.Abs(rate) > 0 ? rate : 1.0f;
                bool reverse = effectiveRate < 0;
                long cacheStartFrame = frameIndex;
                if (!reverse)
                    _forwardAudioCacheRate = effectiveRate;

                if (reverse)
                {
                    StartReverseSlidingAudioCacheFromFrame(frameIndex, fps, effectiveRate, keepPlaying);
                    return;
                }

                _pcmCachePath = Path.Combine(Path.GetTempPath(), $"MxfPlayer_{Guid.NewGuid():N}.pcm");
                using (File.Create(_pcmCachePath)) { }

                long baseTimeMs = TimeMsFromFrame(cacheStartFrame, fps);

                int cacheChannelCount = Math.Clamp(_pcmOutputChannels > 0 ? _pcmOutputChannels : CurrentAudioCount, 1, ChannelMask.Length);
                _fileAudioProvider = new MxfAudioProvider(_pcmCachePath, cacheChannelCount, baseTimeMs, _audioSampleRate)
                {
                    PlaybackRate = GetForwardAudioProviderRate(effectiveRate),
                    TempoRate = GetForwardAudioTempoRate(effectiveRate),
                    Mask = ChannelMask
                };

                _fileAudioProvider.SeekFrame(frameIndex, fps);

                var waveOut = EnsureOutput();
                int generation = _audioCacheGeneration;

                var token = _audioCacheCts.Token;
                string pcmPath = _pcmCachePath;
                string path = CurrentPath;
                var cacheProvider = _fileAudioProvider;

                int? maxDurationMs = reverse
                    ? (int)Math.Ceiling(ReverseAudioCacheWindowMs * Math.Abs(effectiveRate) + GetReverseAudioRefreshBehindMs(effectiveRate))
                    : null;

                _audioCacheTask = Task.Factory.StartNew(() =>
                {
                    CreatePcmCacheFile(path, pcmPath, cacheStartFrame, fps, token, maxDurationMs, GetForwardAudioTempoRate(effectiveRate), cacheProvider.MarkEndOfStream);
                }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                if (handoff)
                {
                    _ = Task.Run(() => SwitchForwardSource(cacheProvider, generation, fps, effectiveRate, token));
                }
                else if (keepPlaying)
                {
                    Task.Run(() =>
                    {
                        WaitForAudioBuffer(frameIndex, fps, effectiveRate, 1000, generation);
                        PlayWaveOutIfCurrent(waveOut, generation);
                    });
                }
            }
        }

        private void SwitchForwardSource(MxfAudioProvider next, int generation, double fps, float rate, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                lock (_audioCacheLock)
                {
                    if (_disposed || generation != _audioCacheGeneration || !_isVideoPlaying ||
                        _waveOut?.PlaybackState != PlaybackState.Playing || _videoRate != rate)
                        return;

                    // The device still owns queued PCM. Start the new source at the
                    // media position where its first sample will actually be heard.
                    long frame = CurrentFrameIndex;
                    long position;
                    lock (_mediaClockGate)
                    {
                        if (ReadPlayingPositionLocked() is not long current) return;
                        position = current;
                    }
                    long queued = Math.Clamp(_outputSource.BytesWritten - position, 0,
                        _audioSampleRate * 4L * AudioOutputLatencyMs / 1000);
                    long target = ClampFrameIndex(frame + (long)Math.Round(queued * fps * rate / (_audioSampleRate * 4d)));
                    if (next.IsFrameDataAvailable(target, fps, (int)Math.Ceiling(rate * AudioOutputLatencyMs)))
                    {
                        next.SeekFrame(target, fps);
                        ReplaceOutputSource(next);
                        return;
                    }
                    if (_audioCacheTask?.IsCompleted == true)
                    {
                        // A failed writer must not leave the old tempo playing indefinitely.
                        StopWaveOutForReposition();
                        return;
                    }
                }
                Thread.Sleep(5);
            }
        }

        private void StartReverseSlidingAudioCacheFromFrame(long frameIndex, double fps, float rate, bool keepPlaying)
        {
            float effectiveRate = rate < 0 ? rate : -Math.Max(1.0f, Math.Abs(rate));
            long reverseWindowFrames = GetReverseAudioSegmentFrames(effectiveRate, fps);
            long cacheStartFrame = Math.Max(0, frameIndex - reverseWindowFrames + 1);
            long cacheEndFrame = ClampFrameIndex(frameIndex);
            int cacheChannelCount = Math.Clamp(_pcmOutputChannels > 0 ? _pcmOutputChannels : CurrentAudioCount, 1, ChannelMask.Length);

            var waveOut = EnsureOutput();
            int generation = _audioCacheGeneration;

            var token = _audioCacheCts?.Token ?? CancellationToken.None;
            string path = CurrentPath;
            int maxDurationMs = (int)Math.Ceiling((cacheEndFrame - cacheStartFrame + 1) * 1000.0 / Math.Max(1.0, fps)) + 500;

            _audioCacheTask = Task.Factory.StartNew(() =>
            {
                double tempoRate = GetReverseAudioTempoRate(effectiveRate);
                byte[] pcm = DecodePcmCacheBytes(path, cacheStartFrame, fps, token, maxDurationMs, clearMeterSamples: !keepPlaying, audioTempoRate: (float)tempoRate);
                if (token.IsCancellationRequested || generation != _audioCacheGeneration)
                {
                    return;
                }

                var provider = new SlidingPcmAudioProvider(cacheChannelCount, _audioSampleRate)
                {
                    Mask = ChannelMask,
                    PlaybackRate = GetReverseAudioProviderRate(effectiveRate)
                };
                provider.ResetWindow(cacheStartFrame, fps, pcm, tempoRate);
                provider.SeekFrame(frameIndex, fps);

                lock (_audioCacheLock)
                {
                    if (token.IsCancellationRequested || generation != _audioCacheGeneration ||
                        Math.Abs(_videoRate - effectiveRate) > 0.001f)
                    {
                        return;
                    }

                    _slidingAudioProvider = provider;
                    _reverseSegment = new ReversePlaybackSegment
                    {
                        StartFrame = cacheStartFrame,
                        EndFrame = cacheEndFrame,
                        Rate = effectiveRate
                    };
                }
            }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            if (keepPlaying)
            {
                Task decodeTask = _audioCacheTask;
                _ = decodeTask.ContinueWith(
                    completedTask =>
                    {
                        if (completedTask.IsCanceled || completedTask.IsFaulted ||
                            token.IsCancellationRequested || generation != _audioCacheGeneration)
                        {
                            return;
                        }

                        PlayWaveOutIfCurrent(waveOut, generation);
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        private void StartReverseSlidingPrepend(long frameIndex, double fps, float rate)
        {
            var provider = _slidingAudioProvider;
            var currentSegment = _reverseSegment;
            if (provider == null || currentSegment == null || string.IsNullOrEmpty(CurrentPath))
                return;

            float effectiveRate = rate < 0 ? rate : -Math.Max(1.0f, Math.Abs(rate));
            long reverseWindowFrames = GetReverseAudioSegmentFrames(effectiveRate, fps);
            long previousStartFrame = currentSegment.StartFrame;
            if (Math.Abs(effectiveRate) >= 4.0f)
                reverseWindowFrames = Math.Min(reverseWindowFrames, FrameFromTimeMs(12000, fps));
            long cacheStartFrame = Math.Max(0, previousStartFrame - reverseWindowFrames);
            if (cacheStartFrame >= previousStartFrame)
                return;

            var token = _audioCacheCts?.Token ?? CancellationToken.None;
            string path = CurrentPath;
            int generation = _audioCacheGeneration;
            int maxDurationMs = (int)Math.Ceiling((previousStartFrame - cacheStartFrame) * 1000.0 / Math.Max(1.0, fps)) + 500;

            _audioCacheTask = Task.Factory.StartNew(() =>
            {
                var prependClock = Stopwatch.StartNew();
                double tempoRate = GetReverseAudioTempoRate(effectiveRate);
                byte[] pcm = DecodePcmCacheBytes(path, cacheStartFrame, fps, token, maxDurationMs, clearMeterSamples: false, audioTempoRate: (float)tempoRate);
                if (token.IsCancellationRequested || generation != _audioCacheGeneration)
                    return;

                if (!provider.PrependWindow(cacheStartFrame, fps, pcm, tempoRate))
                    return;
                if (PlaybackDiagnostics.Enabled)
                    Debug.WriteLine($"[ReverseAudioPrepend] rate={effectiveRate} start={cacheStartFrame} previousStart={previousStartFrame} current={CurrentFrameIndex} elapsedMs={prependClock.ElapsedMilliseconds} pcmBytes={pcm.Length}");

                lock (_audioCacheLock)
                {
                    if (token.IsCancellationRequested || generation != _audioCacheGeneration ||
                        !ReferenceEquals(provider, _slidingAudioProvider))
                    {
                        return;
                    }

                    _reverseSegment = new ReversePlaybackSegment
                    {
                        StartFrame = cacheStartFrame,
                        EndFrame = currentSegment.EndFrame,
                        Rate = effectiveRate
                    };
                }
            }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private float GetForwardAudioTempoRate(float rate)
        {
            return rate > 0 ? rate : 1.0f;
        }

        private float GetForwardAudioProviderRate(float rate)
        {
            return rate > 0 ? 1.0f : rate;
        }

        private double GetReverseAudioTempoRate(float rate)
        {
            return Math.Max(1.0, Math.Abs(rate));
        }

        private float GetReverseAudioProviderRate(float rate)
        {
            return rate < 0 ? -1.0f : 1.0f;
        }

        private long GetReverseAudioSegmentFrames(float rate, double fps)
        {
            double multiplier = Math.Max(1.0, Math.Abs(rate));
            long requestedFrames = (long)Math.Ceiling(ReverseSegmentFrames * multiplier);
            long maxFrames = FrameFromTimeMs(ReverseAudioCacheWindowMs, fps);
            return Math.Max(30, Math.Min(requestedFrames, maxFrames));
        }

        private int GetReverseAudioPreloadFrames(float rate)
        {
            if (Math.Abs(rate) >= 4.0f)
                return (int)Math.Ceiling(Math.Max(1.0, _audioFps) * Math.Abs(rate) * 6.0);
            return (int)Math.Ceiling(ReverseSegmentPreloadFrames * Math.Max(1.0, Math.Abs(rate)));
        }

        private int GetReverseAudioRefreshBehindMs(float rate)
        {
            double multiplier = Math.Max(1.0, Math.Abs(rate));
            int scaled = (int)Math.Ceiling(ReverseAudioCacheRefreshBehindMs * multiplier * 2.0);
            return Math.Max(ReverseAudioMinRefreshBehindMs, scaled);
        }

        private sealed class ReversePlaybackSegment
        {
            public long StartFrame { get; init; }
            public long EndFrame { get; init; }
            public float Rate { get; init; }
            public bool Contains(long frameIndex, float rate)
            {
                return frameIndex >= StartFrame &&
                       frameIndex <= EndFrame &&
                       Math.Abs(Rate - rate) <= 0.001f;
            }
        }

        private int GetInitialReverseAudioBehindMs(float rate)
        {
            double multiplier = Math.Max(1.0, Math.Abs(rate));
            int scaled = (int)Math.Ceiling(ReverseAudioInitialPlaybackMs * multiplier);
            return Math.Clamp(scaled, ReverseAudioInitialPlaybackMs, ReverseAudioInitialMaxSourceMs);
        }

        private static void WaitForTaskQuietly(Task? task, int timeoutMs)
        {
            if (task == null)
                return;

            try
            {
                task.Wait(timeoutMs);
            }
            catch (AggregateException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private bool PlayWaveOutIfCurrent(WaveOutEvent? waveOut, int generation, bool allowStalled = false)
        {
            if (waveOut == null) return false;

            lock (_audioCacheLock)
            {
                if (_disposed || !_isVideoPlaying ||
                    (!allowStalled && (_isPlaybackStalledForVideo || _isPlaybackStalledForAudio)) ||
                    generation != _audioCacheGeneration || !ReferenceEquals(waveOut, _waveOut))
                {
                    if (PlaybackDiagnostics.Enabled)
                        Debug.WriteLine($"[AudioPlayBlocked] playing={_isVideoPlaying} videoStalled={_isPlaybackStalledForVideo} audioStalled={_isPlaybackStalledForAudio} generation={generation} currentGeneration={_audioCacheGeneration} sameOutput={ReferenceEquals(waveOut, _waveOut)}");
                    return false;
                }

                try
                {
                    if (_outputWorkerActive)
                    {
                        if (waveOut.PlaybackState == PlaybackState.Stopped)
                            _pendingOutputGeneration = generation;
                        return true;
                    }

                    var source = (IWaveProvider?)_fileAudioProvider ?? _slidingAudioProvider;
                    if (source == null) return false;
                    ReplaceOutputSource(source);
                    _outputSource.ResetCounter();
                    waveOut.Play();
                    _outputWorkerActive = true;
                    if (PlaybackDiagnostics.Enabled)
                        Debug.WriteLine($"[AudioPlayStarted] rate={_videoRate} frame={CurrentFrameIndex} generation={generation}");
                    ResetMediaClock(_currentFrameIndex);
                    return true;
                }
                catch (ObjectDisposedException) { return false; }
                catch (NullReferenceException ex)
                {
                    System.Diagnostics.Debug.WriteLine("[Audio Play ignored] " + ex.Message);
                    return false;
                }
                catch (InvalidOperationException ex)
                {
                    System.Diagnostics.Debug.WriteLine("[Audio Play ignored] " + ex.Message);
                    return false;
                }
            }
        }

        // One WinMM device per clip. Do not start a second playback worker while
        // the previous one is still returning its native buffers after Stop().
        private sealed class OutputSource : IWaveProvider
        {
            public volatile IWaveProvider? Source;
            public WaveFormat WaveFormat { get; }
            public OutputSource(int sampleRate) => WaveFormat = new WaveFormat(sampleRate, 16, 2);
            private long _bytesWritten;
            public long BytesWritten => Interlocked.Read(ref _bytesWritten);
            public void ResetCounter() => Interlocked.Exchange(ref _bytesWritten, 0);
            public int Read(byte[] buffer, int offset, int count)
            {
                lock (this)
                {
                    int read = Source?.Read(buffer, offset, count) ?? 0;
                    Interlocked.Add(ref _bytesWritten, read);
                    return read;
                }
            }
        }

        private void ReplaceOutputSource(IWaveProvider? next)
        {
            Debug.Assert(Monitor.IsEntered(_audioCacheLock));
            IWaveProvider? previous;
            lock (_outputSource)
            {
                previous = _outputSource.Source;
                _outputSource.Source = next;
            }
            if (previous is MxfAudioProvider file && !ReferenceEquals(file, _fileAudioProvider))
                file.Dispose();
        }

        private OutputSource _outputSource = new(48000);
        private bool _outputWorkerActive;
        private int? _pendingOutputGeneration;

        private WaveOutEvent EnsureOutput()
        {
            Debug.Assert(Monitor.IsEntered(_audioCacheLock));
            if (_waveOut != null) return _waveOut;
            var output = new WaveOutEvent
            {
                DesiredLatency = AudioOutputLatencyMs,
                NumberOfBuffers = AudioOutputBufferCount
            };
            _outputSource = new OutputSource(_audioSampleRate);
            try { output.Init(_outputSource); }
            catch { output.Dispose(); throw; }
            output.PlaybackStopped += OnOutputStopped;
            lock (_mediaClockGate) _waveOut = output;
            return output;
        }

        private void OnOutputStopped(object? sender, StoppedEventArgs args)
        {
            if (sender is not WaveOutEvent output) return;
            lock (_audioCacheLock)
            {
                if (!ReferenceEquals(output, _waveOut))
                {
                    output.Dispose();
                    return;
                }
                _outputWorkerActive = false;
                var pending = _pendingOutputGeneration;
                _pendingOutputGeneration = null;
                if (pending.HasValue)
                    PlayWaveOutIfCurrent(output, pending.Value);
            }
        }

        private void CloseOutput()
        {
            Debug.Assert(Monitor.IsEntered(_audioCacheLock));
            var output = _waveOut;
            if (output == null) return;
            StopWaveOutForReposition();
            lock (_mediaClockGate) _waveOut = null;
            // A running worker owns the buffers until OnOutputStopped.
            if (!_outputWorkerActive) output.Dispose();
            _outputWorkerActive = false;
        }

        private void ResetMediaClock(long displayIndex)
        {
            lock (_mediaClockGate)
            {
                _playbackStartFrame = ClampDisplayIndex(displayIndex);
                _audioClockStartFrame = _playbackStartFrame;
                _audioClockStartBytes = ReadPlayingPositionLocked() ?? 0;
                _playbackClock.Restart();
                Interlocked.Increment(ref _presentationEpoch);
            }
        }

        // Only forward playback uses the device clock. Never query a stopped
        // device or the previous reverse output during a direction change.
        private long? ReadPlayingPositionLocked()
        {
            Debug.Assert(Monitor.IsEntered(_mediaClockGate));
            var waveOut = _waveOut;
            if (!_isVideoPlaying || _videoRate < 0 || _fileAudioProvider == null ||
                waveOut == null || waveOut.PlaybackState != PlaybackState.Playing)
                return null;
            try
            {
                return waveOut.GetPosition();
            }
            catch
            {
                return null;
            }
        }

        private double GetMasterClockElapsedMs()
        {
            if (_audioSampleRate > 0 && ReadPlayingPositionLocked() is long currentBytes)
            {
                long elapsedBytes = Math.Max(0, currentBytes - _audioClockStartBytes);
                return elapsedBytes * 1000.0 / (_audioSampleRate * 4.0);
            }

            return Math.Max(0, _playbackClock.Elapsed.TotalMilliseconds);
        }

        private bool WaitForAudioBuffer(long frameIndex, double fps, float rate, int timeoutMs, int? generation = null, int? rateVersion = null)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (!IsCurrentRate(rateVersion) || (generation.HasValue && generation.Value != Volatile.Read(ref _audioCacheGeneration)))
                    return false;
                var file = _fileAudioProvider;
                var sliding = _slidingAudioProvider;
                if (file == null && sliding == null)
                {
                    if (rate >= 0 || _audioCacheTask == null || _audioCacheTask.IsCompleted)
                        return false;

                    Thread.Sleep(20);
                    continue;
                }

                bool available;
                if (rate < 0)
                {
                    available = sliding != null
                            ? sliding.IsReverseFrameDataAvailable(frameIndex, fps, 500)
                            : file?.IsReverseFrameDataAvailable(frameIndex, fps, 500) == true;
                }
                else
                {
                    available = file?.IsFrameDataAvailable(frameIndex, fps, AudioStallResumeBufferMs) == true;
                }

                if (available)
                    return true;

                Thread.Sleep(20);
            }

            return false;
        }

        public Task<bool> WaitForAudioBufferAsync(long frameIndex, double fps, float rate, int timeoutMs)
        {
            return Task.Run(() => WaitForAudioBuffer(frameIndex, fps, NormalizePlaybackRate(rate), timeoutMs));
        }

        private void CreatePcmCacheFile(string path, string pcmPath, long startFrame, double fps, CancellationToken token, int? maxDurationMs = null, float audioTempoRate = 1.0f, Action? onEndOfStream = null)
        {
            lock (_ffmpegResourceLock)
            {
                try
                {
                    lock (_meterSamplesLock)
                    {
                        _meterSamples.Clear();
                    }

                    InitFFmpeg(path, audioTempoRate);

                    if (_formatContext != null && startFrame > 0)
                    {
                        long startTimeMs = TimeMsFromFrame(startFrame, fps);
                        long seekTarget = startTimeMs * ffmpeg.AV_TIME_BASE / 1000;

                        if (ffmpeg.av_seek_frame(_formatContext, -1, seekTarget, ffmpeg.AVSEEK_FLAG_BACKWARD) >= 0)
                        {
                            foreach (var decoder in _audioDecoders.Values)
                            {
                                if (decoder.Ptr != null)
                                    ffmpeg.avcodec_flush_buffers(decoder.Ptr);
                            }
                        }
                    }

                    using (var output = new FileStream(pcmPath, FileMode.OpenOrCreate, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.DeleteOnClose))
                    {
                        DecodeToFile(output, token, maxDurationMs, TimeMsFromFrame(startFrame, fps), onEndOfStream);
                    }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (SEHException ex)
                {
                    System.Diagnostics.Debug.WriteLine("[AudioCache SEH] " + ex.Message);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("[AudioCache Error] " + ex.Message);
                }
                finally
                {
                    CloseDecodeResources();
                }
            }
        }

        private byte[] DecodePcmCacheBytes(
            string path,
            long startFrame,
            double fps,
            CancellationToken token,
            int maxDurationMs,
            bool clearMeterSamples,
            float audioTempoRate = 1.0f)
        {
            lock (_ffmpegResourceLock)
            {
                try
                {
                    if (clearMeterSamples)
                    {
                        lock (_meterSamplesLock)
                        {
                            _meterSamples.Clear();
                        }
                    }

                    InitFFmpeg(path, audioTempoRate);

                    if (_formatContext != null && startFrame > 0)
                    {
                        long startTimeMs = TimeMsFromFrame(startFrame, fps);
                        long seekTarget = startTimeMs * ffmpeg.AV_TIME_BASE / 1000;

                        if (ffmpeg.av_seek_frame(_formatContext, -1, seekTarget, ffmpeg.AVSEEK_FLAG_BACKWARD) >= 0)
                        {
                            foreach (var decoder in _audioDecoders.Values)
                            {
                                if (decoder.Ptr != null)
                                    ffmpeg.avcodec_flush_buffers(decoder.Ptr);
                            }
                        }
                    }

                    using var output = new MemoryStream();
                    // maxDurationMs describes the source segment. atempo compresses
                    // its PCM duration; requiring source-duration bytes would read
                    // rate times too much media before handing the segment back.
                    int outputDurationMs = Math.Max(1,
                        (int)Math.Ceiling(maxDurationMs / Math.Max(0.001, audioTempoRate)));
                    DecodeToFile(output, token, outputDurationMs, TimeMsFromFrame(startFrame, fps));
                    return output.ToArray();
                }
                catch (OperationCanceledException)
                {
                    return Array.Empty<byte>();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("[AudioCache Memory Error] " + ex.Message);
                    return Array.Empty<byte>();
                }
                finally
                {
                    CloseDecodeResources();
                }
            }
        }

        public Task WaitForFrameBufferAsync(long frameIndex, int timeoutMs = 3000)
        {
            return Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                long displayIndex = DisplayIndexFromMediaFrame(ClampFrameIndex(frameIndex));

                while (sw.ElapsedMilliseconds < timeoutMs)
                {
                    if (_disposed) return;
                    lock (_videoCacheLock)
                    {
                        if (_videoFrameCache.ContainsKey(displayIndex))
                            return;
                    }

                    EnsureVideoDecoderNearCurrentFrame();
                    Thread.Sleep(25);
                }
            });
        }

        public Task<bool> WaitForVideoBufferAheadAsync(long frameIndex, int requiredAheadFrames, int timeoutMs = 3000)
        {
            return WaitForVideoBufferForRateAsync(frameIndex, 1.0f, requiredAheadFrames, timeoutMs);
        }

        public Task<bool> WaitForVideoBufferForRateAsync(long frameIndex, float rate, int requiredFrames, int timeoutMs = 3000, int? rateVersion = null)
        {
            return Task.Run(() =>
            {
                if (requiredFrames <= 0)
                    return true;

                var sw = Stopwatch.StartNew();
                long clampedFrame = DisplayIndexFromMediaFrame(Math.Max(0, frameIndex));
                bool forward = rate >= 0;
                int requiredBufferedFrames = Math.Min(requiredFrames * DisplayUnitsPerFrame, GetMaxCachedVideoFramesForRate(rate));
                long requiredDistance = Math.Max(0, requiredBufferedFrames - 1);
                if (forward)
                    requiredDistance = Math.Min(requiredDistance, Math.Max(0, TotalDisplayUnits - 1 - clampedFrame));
                else
                    requiredDistance = Math.Min(requiredDistance, clampedFrame);

                while (sw.ElapsedMilliseconds < timeoutMs)
                {
                    if (!IsCurrentRate(rateVersion)) return false;
                    lock (_videoCacheLock)
                    {
                        long continuousFrame = GetContinuousCachedFrameLimit(clampedFrame, forward);
                        long bufferedDistance = forward
                            ? continuousFrame - clampedFrame
                            : clampedFrame - continuousFrame;
                        if (continuousFrame >= 0 && bufferedDistance >= requiredDistance)
                        {
                            return true;
                        }
                    }

                    EnsureVideoDecoderNearCurrentFrame();
                    Thread.Sleep(25);
                }

                return false;
            });
        }

        private long ProbeVideoFrameCount(string path, double fps)
        {
            AVFormatContext* formatContext = null;
            if (ffmpeg.avformat_open_input(&formatContext, path, null, null) < 0)
                return 0;

            try
            {
                ffmpeg.avformat_find_stream_info(formatContext, null);

                for (int i = 0; i < formatContext->nb_streams; i++)
                {
                    var stream = formatContext->streams[i];
                    if (stream->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_VIDEO)
                        continue;

                    if (stream->nb_frames > 0)
                        return stream->nb_frames;

                    long duration = stream->duration;
                    AVRational timeBase = stream->time_base;
                    if (duration <= 0 && formatContext->duration > 0)
                    {
                        duration = formatContext->duration;
                        timeBase = new AVRational { num = 1, den = ffmpeg.AV_TIME_BASE };
                    }

                    if (duration > 0)
                    {
                        double seconds = duration * ffmpeg.av_q2d(timeBase);
                        double estimatedFrames = seconds * fps;
                        double nearestFrameCount = Math.Round(estimatedFrames);
                        // Rational rates can produce 55.00000000000001 for 55
                        // frames. Do not wait for a nonexistent extra EOF frame.
                        if (Math.Abs(estimatedFrames - nearestFrameCount) < 0.000001)
                            estimatedFrames = nearestFrameCount;
                        return Math.Max(1, (long)Math.Ceiling(estimatedFrames));
                    }
                }
            }
            finally
            {
                ffmpeg.avformat_close_input(&formatContext);
            }

            return 0;
        }

        private VideoFrameData CreateVideoFrameDataFromFrame(AVFrame* sourceFrame, SwsContext* swsContext, int width, int height)
        {
            var format = (AVPixelFormat)sourceFrame->format;
            bool planar = true;
            int chromaWidth = width;
            int chromaHeight = height;
            switch (format)
            {
                case AVPixelFormat.AV_PIX_FMT_YUV420P:
                case AVPixelFormat.AV_PIX_FMT_YUVJ420P:
                    chromaWidth = (width + 1) / 2;
                    chromaHeight = (height + 1) / 2;
                    break;
                case AVPixelFormat.AV_PIX_FMT_YUV422P:
                case AVPixelFormat.AV_PIX_FMT_YUVJ422P:
                    chromaWidth = (width + 1) / 2;
                    break;
                case AVPixelFormat.AV_PIX_FMT_YUV444P:
                case AVPixelFormat.AV_PIX_FMT_YUVJ444P:
                    break;
                default:
                    planar = false;
                    break;
            }
            bool fullRange = sourceFrame->color_range == AVColorRange.AVCOL_RANGE_JPEG ||
                format == AVPixelFormat.AV_PIX_FMT_YUVJ420P ||
                format == AVPixelFormat.AV_PIX_FMT_YUVJ422P ||
                format == AVPixelFormat.AV_PIX_FMT_YUVJ444P;
            var result = new VideoFrameData(width, height, chromaWidth, chromaHeight,
                planar, fullRange, sourceFrame->colorspace, sourceFrame->chroma_location);
            try
            {
                fixed (byte* destination = result.Pixels)
                {
                    if (planar)
                    {
                        CopyVideoPlane(sourceFrame->data[0], sourceFrame->linesize[0], destination, width, height);
                        CopyVideoPlane(sourceFrame->data[1], sourceFrame->linesize[1], destination + result.YSize, chromaWidth, chromaHeight);
                        CopyVideoPlane(sourceFrame->data[2], sourceFrame->linesize[2], destination + result.YSize + result.ChromaSize, chromaWidth, chromaHeight);
                    }
                    else
                    {
                        // Less common/greater-than-8-bit formats retain the existing
                        // swscale conversion; their scaling and presentation still use D3D11.
                        AVFrame target = default;
                        target.data[0] = destination;
                        target.linesize[0] = width * 4;
                        if (ffmpeg.sws_scale(swsContext, sourceFrame->data, sourceFrame->linesize,
                            0, height, target.data, target.linesize) != height)
                            throw new InvalidOperationException("Video pixel conversion failed.");
                    }
                }
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        private static void CopyVideoPlane(byte* source, int sourceStride, byte* destination, int width, int height)
        {
            for (int row = 0; row < height; row++)
                Buffer.MemoryCopy(source + row * sourceStride, destination + row * width, width, width);
        }

        private void ReleaseVideoFrame(VideoFrameData frame) => frame.Dispose();

        private void DecodeVideoFrameWindow(string path, long startFrame, int decodeGeneration, CancellationToken token, long? endFrameExclusive = null)
        {
            AVFormatContext* formatContext = null;
            if (ffmpeg.avformat_open_input(&formatContext, path, null, null) < 0) return;

            AVCodecContext* codecContext = null;
            SwsContext* swsContext = null;
            VideoFilterGraph? videoFilter = null;
            AVFrame* frame = null;
            AVFrame* filteredFrame = null;
            AVPacket* packet = null;

            try
            {
                ffmpeg.avformat_find_stream_info(formatContext, null);

                int videoStreamIndex = -1;
                for (int i = 0; i < formatContext->nb_streams; i++)
                {
                    if (formatContext->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                    {
                        videoStreamIndex = i;
                        break;
                    }
                }

                if (videoStreamIndex < 0) return;

                var stream = formatContext->streams[videoStreamIndex];
                var codecParameters = stream->codecpar;
                var codec = ffmpeg.avcodec_find_decoder(codecParameters->codec_id);
                if (codec == null) return;

                codecContext = ffmpeg.avcodec_alloc_context3(codec);
                ffmpeg.avcodec_parameters_to_context(codecContext, codecParameters);
                codecContext->thread_count = Math.Max(1, Environment.ProcessorCount - 2);
                codecContext->thread_type = ffmpeg.FF_THREAD_FRAME | ffmpeg.FF_THREAD_SLICE;
                // All forward rates use full decoding and a continuous frame cache.
                if (ffmpeg.avcodec_open2(codecContext, codec, null) < 0) return;

                int width = codecContext->width;
                int height = codecContext->height;
                UpdateVideoFrameCacheLimit(width, height);
                swsContext = ffmpeg.sws_getContext(
                    width, height, codecContext->pix_fmt,
                    width, height, AVPixelFormat.AV_PIX_FMT_BGR0,
                    SwsFastBilinear, null, null, null);

                // Keep one output frame per input frame. Deinterlace marked
                // interlaced pictures before the GPU performs bicubic scaling.
                if (_isInterlaced)
                {
                    AVRational sourceFrameRate = stream->avg_frame_rate.num > 0 && stream->avg_frame_rate.den > 0
                        ? stream->avg_frame_rate
                        : stream->r_frame_rate;
                    videoFilter = new VideoFilterGraph(
                        width, height, codecContext->pix_fmt,
                        stream->time_base, sourceFrameRate, codecContext->sample_aspect_ratio,
                        "yadif=mode=send_frame:parity=auto:deint=interlaced");
                }

                frame = ffmpeg.av_frame_alloc();
                filteredFrame = ffmpeg.av_frame_alloc();
                packet = ffmpeg.av_packet_alloc();

                long seekFrame = Math.Max(0, startFrame - 3);
                long seekTarget = ffmpeg.av_rescale_q(
                    TimeMsFromFrame(seekFrame, _audioFps),
                    new AVRational { num = 1, den = 1000 },
                    stream->time_base);

                if (ffmpeg.av_seek_frame(formatContext, videoStreamIndex, seekTarget, ffmpeg.AVSEEK_FLAG_BACKWARD) >= 0)
                    ffmpeg.avcodec_flush_buffers(codecContext);

                long windowEndFrame = endFrameExclusive ?? (_totalVideoFrames > 0 ? _totalVideoFrames : long.MaxValue);
                long lastWindowFrame = windowEndFrame - 1;
                long fallbackFrameIndex = seekFrame;
                long cachedThroughFrame = startFrame - 1;
                long filterOutputDisplayIndex = -1;

                while (!token.IsCancellationRequested &&
                       IsCurrentVideoDecodeGeneration(decodeGeneration) &&
                       cachedThroughFrame < lastWindowFrame)
                {
                    long readStartTicks = Stopwatch.GetTimestamp();
                    int readResult = ffmpeg.av_read_frame(formatContext, packet);
                    TrackVideoPacketReadPerf(Stopwatch.GetTimestamp() - readStartTicks);
                    if (readResult < 0)
                    {
                        if (readResult == ffmpeg.AVERROR_EOF && !token.IsCancellationRequested &&
                            IsCurrentVideoDecodeGeneration(decodeGeneration))
                        {
                            // Delayed codec pictures and the deinterlacer's final picture remain
                            // buffered at EOF. They include the frame requested by Move Last.
                            ffmpeg.avcodec_send_packet(codecContext, null);
                            DecodeWindowFrames(codecContext, frame, filteredFrame, videoFilter,
                                swsContext, width, height, stream->time_base, stream->start_time,
                                startFrame, windowEndFrame, ref fallbackFrameIndex,
                                ref cachedThroughFrame, ref filterOutputDisplayIndex,
                                decodeGeneration, token);
                            if (videoFilter?.IsReady == true && videoFilter.AddFrame(null))
                            {
                                while (!token.IsCancellationRequested &&
                                    IsCurrentVideoDecodeGeneration(decodeGeneration) &&
                                    videoFilter.TryReceiveFrame(filteredFrame))
                                {
                                    long index = filterOutputDisplayIndex++;
                                    long mediaIndex = MediaFrameFromDisplayIndex(index);
                                    if (index >= 0 && index < TotalDisplayUnits &&
                                        mediaIndex >= startFrame && mediaIndex < windowEndFrame &&
                                        ShouldCacheVideoFrame(index, decodeGeneration))
                                    {
                                        VideoFrameData tail = CreateVideoFrameDataFromFrame(filteredFrame, swsContext, width, height);
                                        AddVideoFrameToCache(index, tail, decodeGeneration);
                                    }
                                    ffmpeg.av_frame_unref(filteredFrame);
                                }
                            }
                        }
                        break;
                    }

                    if (packet->stream_index == videoStreamIndex)
                    {
                        long sendStartTicks = Stopwatch.GetTimestamp();
                        int sendResult = ffmpeg.avcodec_send_packet(codecContext, packet);
                        TrackVideoPacketSendPerf(Stopwatch.GetTimestamp() - sendStartTicks);
                        if (sendResult >= 0)
                        {
                            DecodeWindowFrames(
                                codecContext,
                                frame,
                                filteredFrame,
                                videoFilter,
                                swsContext,
                                width,
                                height,
                                stream->time_base,
                                stream->start_time,
                                startFrame,
                                windowEndFrame,
                                ref fallbackFrameIndex,
                                ref cachedThroughFrame,
                                ref filterOutputDisplayIndex,
                                decodeGeneration,
                                token);

                            if (cachedThroughFrame >= lastWindowFrame)
                            {
                                ffmpeg.av_packet_unref(packet);
                                break;
                            }
                        }
                    }

                    ffmpeg.av_packet_unref(packet);
                }
            }
            finally
            {
                if (packet != null) ffmpeg.av_packet_free(&packet);
                if (filteredFrame != null) ffmpeg.av_frame_free(&filteredFrame);
                if (frame != null) ffmpeg.av_frame_free(&frame);
                videoFilter?.Dispose();
                if (swsContext != null) ffmpeg.sws_freeContext(swsContext);
                if (codecContext != null) ffmpeg.avcodec_free_context(&codecContext);
                if (formatContext != null) ffmpeg.avformat_close_input(&formatContext);
            }
        }

        private void DecodeWindowFrames(
            AVCodecContext* codecContext,
            AVFrame* frame,
            AVFrame* filteredFrame,
            VideoFilterGraph? videoFilter,
            SwsContext* swsContext,
            int width,
            int height,
            AVRational streamTimeBase,
            long streamStartTime,
            long windowStartFrame,
            long windowEndFrame,
            ref long fallbackFrameIndex,
            ref long cachedThroughFrame,
            ref long filterOutputDisplayIndex,
            int decodeGeneration,
            CancellationToken token)
        {
            while (!token.IsCancellationRequested &&
                   IsCurrentVideoDecodeGeneration(decodeGeneration))
            {
                long receiveStartTicks = Stopwatch.GetTimestamp();
                int receiveResult = ffmpeg.avcodec_receive_frame(codecContext, frame);
                TrackVideoReceivePerf(Stopwatch.GetTimestamp() - receiveStartTicks);
                if (receiveResult != 0)
                    break;
                Interlocked.Increment(ref _videoDecodePerfDecodedFrames);

                long frameIndex = GetFrameIndexFromTimestamp(frame, streamTimeBase, streamStartTime, fallbackFrameIndex);
                fallbackFrameIndex++;

                if (frameIndex >= windowEndFrame)
                {
                    // The reverse window already includes extra following frames for
                    // deinterlacing. Finish this decode task here instead of scanning the rest
                    // of the file while waiting for a filtered tail frame.
                    cachedThroughFrame = Math.Max(cachedThroughFrame, windowEndFrame - 1);
                    ffmpeg.av_frame_unref(frame);
                    break;
                }

                long displayIndex = DisplayIndexFromMediaFrame(frameIndex);
                if (frameIndex >= windowStartFrame)
                    WaitForVideoDecodeHeadroom(displayIndex, decodeGeneration, token);

                if (token.IsCancellationRequested || !IsCurrentVideoDecodeGeneration(decodeGeneration))
                {
                    ffmpeg.av_frame_unref(frame);
                    break;
                }

                if (videoFilter?.IsReady == true)
                {
                    if (filterOutputDisplayIndex < 0)
                        filterOutputDisplayIndex = displayIndex;

                    if (videoFilter.AddFrame(frame))
                    {
                        while (videoFilter.TryReceiveFrame(filteredFrame))
                        {
                            long filteredDisplayIndex = filterOutputDisplayIndex;
                            filterOutputDisplayIndex++;
                            long filteredMediaFrameIndex = MediaFrameFromDisplayIndex(filteredDisplayIndex);

                            if (filteredMediaFrameIndex >= windowStartFrame &&
                                filteredDisplayIndex < TotalDisplayUnits &&
                                filteredMediaFrameIndex < windowEndFrame &&
                                ShouldCacheVideoFrame(filteredDisplayIndex, decodeGeneration))
                            {
                                long prepareStartTicks = Stopwatch.GetTimestamp();
                                VideoFrameData filteredData = CreateVideoFrameDataFromFrame(filteredFrame, swsContext, width, height);
                                long prepareTicks = Stopwatch.GetTimestamp() - prepareStartTicks;
                                long cacheStartTicks = Stopwatch.GetTimestamp();
                                bool addedToCache = AddVideoFrameToCache(filteredDisplayIndex, filteredData, decodeGeneration);
                                long cacheTicks = Stopwatch.GetTimestamp() - cacheStartTicks;
                                if (addedToCache)
                                    TrackVideoDecodePerf(prepareTicks, cacheTicks);
                            }

                            if (filteredMediaFrameIndex >= windowStartFrame && filteredMediaFrameIndex < windowEndFrame)
                                cachedThroughFrame = Math.Max(cachedThroughFrame, filteredMediaFrameIndex);

                            ffmpeg.av_frame_unref(filteredFrame);
                        }
                    }
                }
                else
                {
                    if (frameIndex < windowStartFrame)
                    {
                        ffmpeg.av_frame_unref(frame);
                        continue;
                    }

                    if (!ShouldCacheVideoFrame(displayIndex, decodeGeneration))
                    {
                        cachedThroughFrame = Math.Max(cachedThroughFrame, frameIndex);
                        ffmpeg.av_frame_unref(frame);
                        continue;
                    }

                    long prepareStartTicks = Stopwatch.GetTimestamp();
                    VideoFrameData frameData = CreateVideoFrameDataFromFrame(frame, swsContext, width, height);
                    long prepareTicks = Stopwatch.GetTimestamp() - prepareStartTicks;
                    long cacheStartTicks = Stopwatch.GetTimestamp();
                    bool addedToCache = AddVideoFrameToCache(displayIndex, frameData, decodeGeneration);
                    long cacheTicks = Stopwatch.GetTimestamp() - cacheStartTicks;

                    if (addedToCache)
                    {
                        cachedThroughFrame = Math.Max(cachedThroughFrame, frameIndex);
                        TrackVideoDecodePerf(prepareTicks, cacheTicks);
                    }
                }

                ffmpeg.av_frame_unref(frame);
            }
        }

        private void TrackVideoPacketReadPerf(long readTicks)
        {
            Interlocked.Increment(ref _videoDecodePerfPackets);
            Interlocked.Add(ref _videoDecodePerfReadTicks, readTicks);
        }

        private void TrackVideoPacketSendPerf(long sendTicks)
        {
            Interlocked.Increment(ref _videoDecodePerfSendPackets);
            Interlocked.Add(ref _videoDecodePerfSendTicks, sendTicks);
        }

        private void TrackVideoReceivePerf(long receiveTicks)
        {
            Interlocked.Increment(ref _videoDecodePerfReceiveFrames);
            Interlocked.Add(ref _videoDecodePerfReceiveTicks, receiveTicks);
        }

        private void TrackVideoDecodePerf(long prepareTicks, long cacheTicks)
        {
            long frames = Interlocked.Increment(ref _videoDecodePerfFrames);
            Interlocked.Add(ref _videoDecodePerfPrepareTicks, prepareTicks);
            Interlocked.Add(ref _videoDecodePerfCacheTicks, cacheTicks);

            if (_videoDecodePerfClock.ElapsedMilliseconds < 1000)
                return;

            lock (_lock)
            {
                if (_videoDecodePerfClock.ElapsedMilliseconds < 1000)
                    return;

                double elapsedSeconds = Math.Max(0.001, _videoDecodePerfClock.Elapsed.TotalSeconds);
                long totalPackets = Interlocked.Exchange(ref _videoDecodePerfPackets, 0);
                long totalReadTicks = Interlocked.Exchange(ref _videoDecodePerfReadTicks, 0);
                long totalSendPackets = Interlocked.Exchange(ref _videoDecodePerfSendPackets, 0);
                long totalSendTicks = Interlocked.Exchange(ref _videoDecodePerfSendTicks, 0);
                long totalReceiveFrames = Interlocked.Exchange(ref _videoDecodePerfReceiveFrames, 0);
                long totalDecodedFrames = Interlocked.Exchange(ref _videoDecodePerfDecodedFrames, 0);
                long totalReceiveTicks = Interlocked.Exchange(ref _videoDecodePerfReceiveTicks, 0);
                long totalFrames = Interlocked.Exchange(ref _videoDecodePerfFrames, 0);
                long totalPrepareTicks = Interlocked.Exchange(ref _videoDecodePerfPrepareTicks, 0);
                long totalCacheTicks = Interlocked.Exchange(ref _videoDecodePerfCacheTicks, 0);
                long totalThrottleTicks = Interlocked.Exchange(ref _videoDecodePerfThrottleTicks, 0);
                double throttleSeconds = totalThrottleTicks / (double)Stopwatch.Frequency;
                double activeSeconds = Math.Max(0.001, elapsedSeconds - throttleSeconds);
                double readMs = AverageMilliseconds(totalReadTicks, totalPackets);
                double sendMs = AverageMilliseconds(totalSendTicks, totalSendPackets);
                double receiveMs = AverageMilliseconds(totalReceiveTicks, totalReceiveFrames);
                double prepareMs = totalFrames > 0
                    ? totalPrepareTicks * 1000.0 / Stopwatch.Frequency / totalFrames
                    : 0;
                double cacheMs = AverageMilliseconds(totalCacheTicks, totalFrames);

                if (PlaybackDiagnostics.Enabled)
                    Debug.WriteLine(
                    $"[VideoDecodePerf] fps={totalFrames / elapsedSeconds:0.0} " +
                    $"activeFps={totalFrames / activeSeconds:0.0} " +
                    $"decodedFps={totalDecodedFrames / elapsedSeconds:0.0} decodedActiveFps={totalDecodedFrames / activeSeconds:0.0} presentationGap={GetForwardPresentationGap()} " +
                    $"readMs={readMs:0.00} sendMs={sendMs:0.00} receiveMs={receiveMs:0.00} " +
                    $"prepareMs={prepareMs:0.00} cacheMs={cacheMs:0.00} " +
                    $"throttleMs={throttleSeconds * 1000.0:0} frames={totalFrames} packets={totalPackets}");

                _videoDecodePerfClock.Restart();
            }
        }

        private static double AverageMilliseconds(long ticks, long count)
        {
            return count > 0
                ? ticks * 1000.0 / Stopwatch.Frequency / count
                : 0;
        }

        private void WaitForVideoDecodeHeadroom(long frameIndex, int decodeGeneration, CancellationToken token)
        {
            if (_videoRate < 0)
                return;

            while (!token.IsCancellationRequested && IsCurrentVideoDecodeGeneration(decodeGeneration))
            {
                long currentFrame = Interlocked.Read(ref _currentFrameIndex);

                if (frameIndex - currentFrame < GetForwardHighWaterDisplayFrames(_videoRate))
                    return;

                long throttleStartTicks = Stopwatch.GetTimestamp();
                Thread.Sleep(10);
                Interlocked.Add(ref _videoDecodePerfThrottleTicks, Stopwatch.GetTimestamp() - throttleStartTicks);
            }
        }

        private long GetFrameIndexFromTimestamp(AVFrame* frame, AVRational streamTimeBase, long streamStartTime, long fallbackFrameIndex)
        {
            if (frame->best_effort_timestamp == ffmpeg.AV_NOPTS_VALUE)
                return fallbackFrameIndex;

            long timestamp = frame->best_effort_timestamp;
            if (streamStartTime != ffmpeg.AV_NOPTS_VALUE)
                timestamp -= streamStartTime;

            long timeMs = ffmpeg.av_rescale_q(
                timestamp,
                streamTimeBase,
                new AVRational { num = 1, den = 1000 });

            return FrameFromTimeMs(timeMs, _audioFps);
        }

        private bool IsCurrentVideoDecodeGeneration(int decodeGeneration)
        {
            return Volatile.Read(ref _videoDecodeGeneration) == decodeGeneration;
        }

        private bool AddVideoFrameToCache(long frameIndex, VideoFrameData frameData, int decodeGeneration)
        {
            List<VideoFrameData>? framesToRelease = null;
            bool addedToCache = false;

            lock (_videoCacheLock)
            {
                if (!ShouldCacheVideoFrameLocked(frameIndex, decodeGeneration))
                {
                    framesToRelease = new List<VideoFrameData>(capacity: 1) { frameData };
                }
                else
                {
                    _videoFrameCache[frameIndex] = frameData;
                    addedToCache = true;

                    int maxCachedFrames = GetMaxCachedVideoFramesForRate(_videoRate);
                    int trimTriggerFrames = maxCachedFrames + Math.Max(12, maxCachedFrames / 10);
                    if (_videoFrameCache.Count > trimTriggerFrames)
                    {
                        framesToRelease = new List<VideoFrameData>();
                        TrimVideoFrameCacheLocked(maxCachedFrames, framesToRelease);
                    }
                }
            }

            ReleaseVideoFrames(framesToRelease);
            return addedToCache;
        }

        private bool ShouldCacheVideoFrame(long frameIndex, int decodeGeneration)
        {
            lock (_videoCacheLock)
                return ShouldCacheVideoFrameLocked(frameIndex, decodeGeneration);
        }

        private bool ShouldCacheVideoFrameLocked(long frameIndex, int decodeGeneration)
        {
            return IsCurrentVideoDecodeGeneration(decodeGeneration) &&
                   !IsForwardFrameTooFarAheadLocked(frameIndex) &&
                   !_videoFrameCache.ContainsKey(frameIndex);
        }

        private bool IsForwardFrameTooFarAheadLocked(long frameIndex)
        {
            if (_videoRate < 0)
                return false;

            int horizonFrames = GetForwardDecodeWindowDisplayFrames(_videoRate);
            return frameIndex > _currentFrameIndex + horizonFrames;
        }

        private void UpdateVideoFrameCacheLimit(int width, int height)
        {
            long frameBytes = Math.Max(1L, width) * Math.Max(1L, height) * 4L;
            int targetFrames = (int)Math.Clamp(
                VideoFrameCacheBudgetBytes / frameBytes,
                MinCachedVideoFrames,
                MaxCachedVideoFrames);
            List<VideoFrameData>? framesToRelease = null;

            lock (_videoCacheLock)
            {
                _maxCachedVideoFrames = targetFrames;
                if (_videoFrameCache.Count > targetFrames)
                {
                    framesToRelease = new List<VideoFrameData>();
                    TrimVideoFrameCacheLocked(targetFrames, framesToRelease);
                }
            }

            ReleaseVideoFrames(framesToRelease);
        }

        private void TrimVideoFrameCacheLocked(int maxCachedFrames, List<VideoFrameData> framesToRelease)
        {
            while (_videoFrameCache.Count > maxCachedFrames)
            {
                long victimIndex = FindVideoCacheTrimVictimLocked();
                if (victimIndex == long.MinValue)
                    break;

                if (_videoFrameCache.Remove(victimIndex, out var oldFrame))
                    framesToRelease.Add(oldFrame);
            }
        }

        private long FindVideoCacheTrimVictimLocked()
        {
            long victimIndex = long.MinValue;

            if (_videoRate >= 0)
            {
                long keepAfterFrame = _currentFrameIndex - 3;
                foreach (long index in _videoFrameCache.Keys)
                {
                    if (index == _displayedVideoFrameIndex || index >= keepAfterFrame)
                        continue;

                    if (victimIndex == long.MinValue || index < victimIndex)
                        victimIndex = index;
                }
            }
            else
            {
                long keepBeforeFrame = _currentFrameIndex + 3;
                foreach (long index in _videoFrameCache.Keys)
                {
                    if (index == _displayedVideoFrameIndex || index <= keepBeforeFrame)
                        continue;

                    if (victimIndex == long.MinValue || index > victimIndex)
                        victimIndex = index;
                }
            }

            if (victimIndex != long.MinValue)
                return victimIndex;

            long farthestDistance = -1;
            foreach (long index in _videoFrameCache.Keys)
            {
                if (index == _displayedVideoFrameIndex)
                    continue;

                long distance = Math.Abs(index - _currentFrameIndex);
                if (distance < 3 || distance <= farthestDistance)
                    continue;

                farthestDistance = distance;
                victimIndex = index;
            }

            return victimIndex;
        }

        private void ReleaseVideoFrames(List<VideoFrameData>? frames)
        {
            if (frames == null)
                return;

            foreach (var frame in frames)
                ReleaseVideoFrame(frame);
        }

        private void ClearVideoFrameCacheLocked()
        {
            foreach (var frame in _videoFrameCache.Values)
                ReleaseVideoFrame(frame);

            _videoFrameCache.Clear();
        }

        private void InitFFmpeg(string path, float rate)
        {
            AVFormatContext* pFormatContext = null;
            if (ffmpeg.avformat_open_input(&pFormatContext, path, null, null) < 0) return;
            _formatContext = pFormatContext;

            ffmpeg.avformat_find_stream_info(_formatContext, null);

            _audioStreamIndices.Clear();
            _audioDecoders.Clear();

            for (int i = 0; i < _formatContext->nb_streams; i++)
            {
                var stream = _formatContext->streams[i];
                if (stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
                {
                    var codec = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
                    var codecCtx = ffmpeg.avcodec_alloc_context3(codec);
                    ffmpeg.avcodec_parameters_to_context(codecCtx, stream->codecpar);
                    ffmpeg.avcodec_open2(codecCtx, codec, null);

                    _audioStreamIndices.Add(i);
                    _audioDecoders[i] = new PointerWrapper<AVCodecContext> { Ptr = codecCtx };
                    if (_audioStreamIndices.Count >= 8) break;
                }
            }

            _activeAudioTrackCount = _audioStreamIndices.Count;
            UpdateFilterGraph(rate);

        }
        public void UpdateFilterGraph(float rate)
        {
            lock (_lock)
            {
                ReleaseAudioFilterGraph();
                _waveProvider?.ClearBuffer();
                if (_activeAudioTrackCount == 0 || _audioDecoders.Count == 0) return;

                AVFilterInOut* inputs = null;
                AVFilterInOut* outputs = null;
                try
                {
                    _filterReady = TryBuildAudioFilter(rate, ref inputs, ref outputs);
                }
                finally
                {
                    ffmpeg.avfilter_inout_free(&inputs);
                    ffmpeg.avfilter_inout_free(&outputs);
                    if (!_filterReady) ReleaseAudioFilterGraph();
                }
            }
        }

        private void ReleaseAudioFilterGraph()
        {
            _filterReady = false;
            _sinkContext = null;
            if (_filterGraph != null)
            {
                var graph = _filterGraph;
                ffmpeg.avfilter_graph_free(&graph);
                _filterGraph = null;
            }
            if (_srcContexts != null)
            {
                Marshal.FreeHGlobal((IntPtr)_srcContexts);
                _srcContexts = null;
            }
        }

        private static bool ConfigureFilterGraph(AVFilterGraph* graph, string description,
            AVFilterInOut** inputs, AVFilterInOut** outputs, string kind)
        {
            int result = ffmpeg.avfilter_graph_parse_ptr(graph, description, inputs, outputs, null);
            if (result < 0)
            {
                Debug.WriteLine($"[FFmpeg Filter Error] {kind} parse: {GetFfmpegError(result)}");
                return false;
            }
            result = ffmpeg.avfilter_graph_config(graph, null);
            if (result >= 0) return true;
            Debug.WriteLine($"[FFmpeg Filter Error] {kind} config: {GetFfmpegError(result)}");
            return false;
        }

        private bool TryBuildAudioFilter(float rate, ref AVFilterInOut* inputs, ref AVFilterInOut* outputs)
        {
            _filterGraph = ffmpeg.avfilter_graph_alloc();
            if (_filterGraph == null) return false;
            AVFilter* abuffer = ffmpeg.avfilter_get_by_name("abuffer");
            AVFilter* abuffersink = ffmpeg.avfilter_get_by_name("abuffersink");
            if (abuffer == null || abuffersink == null) return false;
            _srcContexts = (AVFilterContext**)Marshal.AllocHGlobal(sizeof(AVFilterContext*) * _activeAudioTrackCount);

            for (int i = 0; i < _activeAudioTrackCount; i++)
            {
                int streamIdx = _audioStreamIndices[i];
                var ctx = _audioDecoders[streamIdx].Ptr;

                string sampleFormat = ffmpeg.av_get_sample_fmt_name(ctx->sample_fmt) ?? "";
                string channelLayout = GetAudioChannelLayout(ctx);
                if (ctx->sample_rate <= 0 || string.IsNullOrWhiteSpace(sampleFormat) || string.IsNullOrWhiteSpace(channelLayout))
                {
                    System.Diagnostics.Debug.WriteLine("[FFmpeg Filter Error] Audio stream has incomplete format information.");
                    return false;
                }

                string args = $"sample_rate={ctx->sample_rate}:sample_fmt={sampleFormat}:channel_layout={channelLayout}";

                AVFilterContext* srcCtx;
                string name = $"in{i}";
                int createRet = ffmpeg.avfilter_graph_create_filter(&srcCtx, abuffer, name, args, null, _filterGraph);
                if (createRet < 0 || srcCtx == null)
                {
                    System.Diagnostics.Debug.WriteLine($"[FFmpeg Filter Error] Failed to create audio source filter: {GetFfmpegError(createRet)}");
                    return false;
                }

                _srcContexts[i] = srcCtx;

                var currOut = ffmpeg.avfilter_inout_alloc();
                if (currOut == null) return false;
                currOut->filter_ctx = srcCtx;
                currOut->pad_idx = 0;
                currOut->next = outputs;
                outputs = currOut;
                currOut->name = ffmpeg.av_strdup(name);
                if (currOut->name == null) return false;
            }

            AVFilterContext* sinkCtx = null;
            int sinkRet = ffmpeg.avfilter_graph_create_filter(&sinkCtx, abuffersink, "out", null, null, _filterGraph);
            if (sinkRet < 0 || sinkCtx == null)
            {
                System.Diagnostics.Debug.WriteLine($"[FFmpeg Filter Error] Failed to create audio sink filter: {GetFfmpegError(sinkRet)}");
                return false;
            }

            inputs = ffmpeg.avfilter_inout_alloc();
            if (inputs == null) return false;
            inputs->name = ffmpeg.av_strdup("out");
            if (inputs->name == null) return false;
            inputs->filter_ctx = sinkCtx;

            fixed (AVFilterInOut** inputPtr = &inputs, outputPtr = &outputs)
            {
                if (!ConfigureFilterGraph(_filterGraph, BuildFilterDesc(rate), inputPtr, outputPtr, "audio"))
                    return false;
            }

            // ExtractPcm reads interleaved 16-bit samples from a single plane.
            var format = (AVSampleFormat)ffmpeg.av_buffersink_get_format(sinkCtx);
            if (format != AVSampleFormat.AV_SAMPLE_FMT_S16)
            {
                Debug.WriteLine($"[FFmpeg Filter Error] Expected packed S16 audio, got {format}.");
                return false;
            }

            _sinkContext = sinkCtx;
            return true;
        }

        private string GetAudioChannelLayout(AVCodecContext* ctx)
        {
            int channels = ctx->ch_layout.nb_channels;
            if (channels <= 0)
                return "";

            byte[] layoutName = new byte[128];
            fixed (byte* pLayout = layoutName)
                ffmpeg.av_channel_layout_describe(&ctx->ch_layout, pLayout, (ulong)layoutName.Length);

            string describedLayout = System.Text.Encoding.UTF8.GetString(layoutName).TrimEnd('\0');
            if (!string.IsNullOrWhiteSpace(describedLayout) && !describedLayout.StartsWith("0 channels", StringComparison.OrdinalIgnoreCase))
                return describedLayout;

            return channels switch
            {
                1 => "mono",
                2 => "stereo",
                3 => "2.1",
                4 => "quad",
                5 => "5.0",
                6 => "5.1",
                7 => "6.1",
                8 => "7.1",
                _ => ""
            };
        }

        private static string GetFfmpegError(int errorCode)
        {
            if (errorCode >= 0)
                return "";

            byte* errBuff = (byte*)Marshal.AllocHGlobal(256);
            try
            {
                ffmpeg.av_strerror(errorCode, errBuff, 256);
                return Marshal.PtrToStringAnsi((IntPtr)errBuff) ?? errorCode.ToString(CultureInfo.InvariantCulture);
            }
            finally
            {
                Marshal.FreeHGlobal((IntPtr)errBuff);
            }
        }

        private string BuildFilterDesc(float rate)
        {
            string merge;
            if (_activeAudioTrackCount == 1)
            {
                merge = "[in0]anull[merged]";
            }
            else
            {
                merge = "";
                for (int i = 0; i < _activeAudioTrackCount; i++)
                    merge += $"[in{i}]";

                merge += $"amerge=inputs={_activeAudioTrackCount}[merged]";
            }

            string tempoFilters = "";
        
            if (rate <= 0)
            {
                tempoFilters = "volume=0";
            }
            else
            {
                
                List<string> filters = new List<string>();
                float tempRate = rate;
                while (tempRate > 2.0f) { filters.Add("atempo=2.0"); tempRate /= 2.0f; }
                while (tempRate < 0.5f) { filters.Add("atempo=0.5"); tempRate /= 0.5f; }
                if (tempRate != 1.0f || filters.Count == 0) filters.Add($"atempo={tempRate:F2}");
                tempoFilters = string.Join(",", filters);
            }

            return $"{merge};[merged]{tempoFilters},aresample={_audioSampleRate},aformat=sample_fmts=s16:sample_rates={_audioSampleRate}";
        }
        public float GetChannelLevelAtTime(int channel, long currentTimeMs)
        {
            long frameIndex = ClampFrameIndex(FrameFromTimeMs(currentTimeMs, _audioFps));

            lock (_lastFrameAudioPeaksLock)
            {
                if (_lastFrameAudioPeakFrame == frameIndex &&
                    channel >= 0 &&
                    channel < _lastFrameAudioPeaks.Length)
                {
                    return _lastFrameAudioPeaks[channel];
                }
            }

            float meterPeak = GetMeterSamplePeak(channel, currentTimeMs);
            if (_isVideoPlaying)
                return meterPeak;

            // Paused inspection uses the interval ending at the displayed frame.
            if (frameIndex == 0)
                return 0f;
            long inspectedAudioFrame = frameIndex - 1;
            if (_videoRate < 0 && _slidingAudioProvider is { } sliding)
                return sliding.GetChannelPeakAtFrame(inspectedAudioFrame, _audioFps, channel);

            return _fileAudioProvider?.GetChannelPeakAtFrame(inspectedAudioFrame, _audioFps, channel) ?? 0f;
        }

        private float GetMeterSamplePeak(int channel, long currentTimeMs)
        {
            const long windowMs = 120;
            float peak = 0f;

            lock (_meterSamplesLock)
            {
                // Timestamp buckets also handle interleaved channels whose
                // samples are not globally ordered by presentation time.
                long firstBucket = (currentTimeMs - windowMs) / MeterSampleBucketMs;
                long lastBucket = currentTimeMs / MeterSampleBucketMs;
                for (long bucket = firstBucket; bucket <= lastBucket; bucket++)
                {
                    if (!_meterSamples.TryGetValue(bucket, out var samples))
                        continue;
                    foreach (var s in samples)
                    {
                        if (s.Channel == channel && s.TimeMs <= currentTimeMs &&
                            s.TimeMs >= currentTimeMs - windowMs)
                            peak = Math.Max(peak, s.Peak);
                    }
                }
            }

            return peak;
        }
        private void DecodeToFile(Stream output, CancellationToken token, int? maxDurationMs = null, long minOutputTimeMs = 0, Action? onEndOfStream = null)
        {
            AVPacket* packet = ffmpeg.av_packet_alloc();
            AVFrame* frame = ffmpeg.av_frame_alloc();
            AVFrame* filtFrame = ffmpeg.av_frame_alloc();
            long maxOutputBytes = -1;
            if (maxDurationMs.HasValue && maxDurationMs.Value > 0)
            {
                int channels = Math.Clamp(_pcmOutputChannels > 0 ? _pcmOutputChannels : CurrentAudioCount, 1, ChannelMask.Length);
                maxOutputBytes = (_audioSampleRate * channels * 2L * maxDurationMs.Value) / 1000;
            }

            try
            {
                while (!token.IsCancellationRequested)
                {
                    int readRet;

                    lock (_lock)
                    {
                        if (_formatContext == null)
                            break;

                        readRet = ffmpeg.av_read_frame(_formatContext, packet);
                    }

                    if (readRet < 0)
                    {
                        if (readRet != ffmpeg.AVERROR_EOF || token.IsCancellationRequested)
                            return;

                        // Drain every decoder before closing any input of the shared merge filter.
                        foreach (int streamIndex in _audioStreamIndices)
                        {
                            if (!DecodePacket(streamIndex, null, frame, filtFrame))
                                return;
                        }

                        lock (_lock)
                        {
                            if (!_filterReady || _srcContexts == null || _sinkContext == null)
                                return;
                            for (int i = 0; i < _activeAudioTrackCount; i++)
                            {
                                if (token.IsCancellationRequested) return;
                                int result = ffmpeg.av_buffersrc_add_frame_flags(_srcContexts[i], null, 0);
                                if (result < 0 && result != ffmpeg.AVERROR_EOF)
                                {
                                    Debug.WriteLine($"[Audio EOF] Input {i}: {GetFfmpegError(result)}");
                                    return;
                                }
                            }
                            if (!WriteFilteredAudio(filtFrame, draining: true)) return;
                        }

                        output.Flush();
                        if (!token.IsCancellationRequested) onEndOfStream?.Invoke();
                        return;
                    }

                    if (_audioDecoders.ContainsKey(packet->stream_index) &&
                        !DecodePacket(packet->stream_index, packet, frame, filtFrame))
                        return;
                    ffmpeg.av_packet_unref(packet);
                }
            }
            finally
            {
                ffmpeg.av_packet_free(&packet);
                ffmpeg.av_frame_free(&frame);
                ffmpeg.av_frame_free(&filtFrame);
            }

            bool DecodePacket(int streamIndex, AVPacket* input, AVFrame* decoded, AVFrame* filtered)
            {
                if (token.IsCancellationRequested) return false;
                int idx = _audioStreamIndices.IndexOf(streamIndex);
                var decoder = _audioDecoders[streamIndex].Ptr;
                int sendRet = ffmpeg.avcodec_send_packet(decoder, input);
                if (sendRet < 0)
                {
                    if (input != null || sendRet == ffmpeg.AVERROR_EOF) return true;
                    Debug.WriteLine($"[Audio EOF] Decoder {streamIndex}: {GetFfmpegError(sendRet)}");
                    return false;
                }

                while (!token.IsCancellationRequested)
                {
                    int recvRet = ffmpeg.avcodec_receive_frame(decoder, decoded);
                    if (recvRet == ffmpeg.AVERROR_EOF) return true;
                    if (recvRet < 0)
                    {
                        if (input != null) return true;
                        Debug.WriteLine($"[Audio EOF] Decoder {streamIndex}: {GetFfmpegError(recvRet)}");
                        return false;
                    }

                    var stream = _formatContext->streams[streamIndex];
                    long ptsMs = 0;
                    bool hasPts = decoded->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE;

                    if (hasPts)
                    {
                        ptsMs = ffmpeg.av_rescale_q(
                            decoded->best_effort_timestamp,
                            stream->time_base,
                            new AVRational { num = 1, den = 1000 }
                        );

                        long frameDurationMs = decoded->sample_rate > 0
                            ? (long)Math.Ceiling(decoded->nb_samples * 1000.0 / decoded->sample_rate)
                            : 0;

                        if (minOutputTimeMs > 0 && ptsMs + frameDurationMs <= minOutputTimeMs)
                        {
                            ffmpeg.av_frame_unref(decoded);
                            continue;
                        }
                    }

                    if (idx >= 0)
                    {
                        // Flatten tracks in stream order: stereo L/R become CH1/CH2.
                        int channelOffset = 0;
                        for (int track = 0; track < idx; track++)
                            channelOffset += _audioDecoders[_audioStreamIndices[track]].Ptr->ch_layout.nb_channels;

                        lock (_meterSamplesLock)
                        {
                            long bucket = ptsMs / MeterSampleBucketMs;
                            if (!_meterSamples.TryGetValue(bucket, out var samples))
                                _meterSamples[bucket] = samples = new List<MeterSample>();
                            for (int ch = 0; ch < decoded->ch_layout.nb_channels && channelOffset + ch < 8; ch++)
                            {
                                samples.Add(new MeterSample
                                {
                                    TimeMs = ptsMs,
                                    Channel = channelOffset + ch,
                                    Peak = CalculatePeakFromFrame(decoded, ch)
                                });
                            }
                        }
                    }

                    lock (_lock)
                    {
                        if (_filterReady && _srcContexts != null && _sinkContext != null && idx >= 0)
                        {
                            int addRet = ffmpeg.av_buffersrc_add_frame_flags(
                                _srcContexts[idx], decoded, (int)AV_BUFFERSRC_FLAG_KEEP_REF);
                            if (addRet >= 0)
                            {
                                if (!WriteFilteredAudio(filtered, draining: false)) return false;
                            }
                            else if (input == null)
                            {
                                Debug.WriteLine($"[Audio EOF] Filter input {idx}: {GetFfmpegError(addRet)}");
                                return false;
                            }
                        }
                    }

                    ffmpeg.av_frame_unref(decoded);
                }
                return false;
            }

            bool WriteFilteredAudio(AVFrame* filtered, bool draining)
            {
                while (!token.IsCancellationRequested)
                {
                    int result = ffmpeg.av_buffersink_get_frame(_sinkContext, filtered);
                    if (result == ffmpeg.AVERROR_EOF) return true;
                    if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) && !draining) return true;
                    if (result < 0)
                    {
                        Debug.WriteLine($"[Audio Filter] Read output: {GetFfmpegError(result)}");
                        return false;
                    }

                    byte[] pcmData = ExtractPcm(filtered);
                    ffmpeg.av_frame_unref(filtered);
                    if (pcmData.Length == 0) continue;
                    output.Write(pcmData, 0, pcmData.Length);
                    if (maxOutputBytes > 0 && output.Length >= maxOutputBytes) return false;
                }
                return false;
            }
        }

        private class MeterSample
        {
            public long TimeMs;
            public int Channel;
            public float Peak;
        }

        private const long MeterSampleBucketMs = 120;
        private readonly Dictionary<long, List<MeterSample>> _meterSamples = new();
        private readonly object _meterSamplesLock = new();
        private readonly float[] _lastFrameAudioPeaks = new float[8];
        private readonly object _lastFrameAudioPeaksLock = new();
        private long _lastFrameAudioPeakFrame = -1;
        private byte[] ExtractPcm(AVFrame* frame)
        {
            int channels = frame->ch_layout.nb_channels;
            if (channels > 0)
                _pcmOutputChannels = Math.Clamp(channels, 1, ChannelMask.Length);
            int size = ffmpeg.av_samples_get_buffer_size(null, channels, frame->nb_samples, AVSampleFormat.AV_SAMPLE_FMT_S16, 1);
            byte[] res = new byte[size];
            Marshal.Copy((IntPtr)frame->data[0], res, 0, size);
            return res;
        }


        private void PauseCore()
        {
            Interlocked.Increment(ref _presentationEpoch);
            bool needsExactFrame = _isVideoPlaying && _videoRate >= 2.0f;
            _isVideoPlaying = false;
            _isPlaybackStalledForVideo = false;
            _isPlaybackStalledForAudio = false;
            _playbackClock.Stop();
            StopWaveOutForReposition();

            if (needsExactFrame && !HasCurrentVideoFrame)
                EnsureVideoDecoderNearCurrentFrame(forceRestart: true);

          
            _waveProvider?.ClearBuffer();
        }

        private void StopWaveOutForReposition()
        {
            lock (_audioCacheLock)
            lock (_mediaClockGate)
            {
                _pendingOutputGeneration = null;
                try { _waveOut?.Stop(); } catch { }
                ReplaceOutputSource(null);
            }
        }

        private void ResumeAudioCore(int audioBufferTimeoutMs = 3000, bool waitForPreviousCache = true)
        {
            if (_disposed) return;
            StopFrameAudioOutput();
            ClearFrameAudioPeaks();
            long currentMediaFrame = CurrentFrameIndex;
            SeekAudioByFrameCore(currentMediaFrame, _audioFps, waitForPreviousCache);
            var waveOut = _waveOut;
            int generation = _audioCacheGeneration;
            _isVideoPlaying = true;

            if (audioBufferTimeoutMs > 0)
            {
                bool audioReady = WaitForAudioBuffer(currentMediaFrame, _audioFps, _videoRate, audioBufferTimeoutMs);
                if (PlaybackDiagnostics.Enabled)
                    Debug.WriteLine($"[AudioResume] rate={_videoRate} frame={currentMediaFrame} ready={audioReady} generation={generation} cacheTask={_audioCacheTask?.Status} videoStalled={_isPlaybackStalledForVideo} audioStalled={_isPlaybackStalledForAudio}");
                // Explicit resume replaces the previous stall once both streams
                // are ready. Otherwise that stale flag blocks audio before it
                // is cleared below, leaving only the video clock running.
                bool resumeStalledPlayback = audioReady && IsVideoFrameCached(_currentFrameIndex);
                if (!PlayWaveOutIfCurrent(waveOut, generation, allowStalled: resumeStalledPlayback))
                    ResetMediaClock(_currentFrameIndex);
            }
            else
            {
                long frameIndex = currentMediaFrame;
                double fps = _audioFps;
                float rate = _videoRate;

                Task.Run(() =>
                {
                    WaitForAudioBuffer(frameIndex, fps, rate, 1000, generation);
                    PlayWaveOutIfCurrent(waveOut, generation);
                });
                ResetMediaClock(_currentFrameIndex);
            }

            _isPlaybackStalledForVideo = false;
            _isPlaybackStalledForAudio = false;
            // Seek/rate preparation already positioned the decoder. Keep its
            // buffered run instead of seeking the same GOP again on resume.
            EnsureVideoDecoderNearCurrentFrame();
        }

        private void SetAudioRateCore(float rate, bool waitForBuffer = true, bool continuousForward = false)
        {
            float effectiveRate = Math.Abs(rate) > 0 ? rate : 1.0f;

            if (effectiveRate >= 0)
            {
                if (CanReuseForwardAudioCache(CurrentFrameIndex, effectiveRate))
                    return;

                if (_fileAudioProvider != null)
                    _fileAudioProvider.PlaybackRate = GetForwardAudioProviderRate(effectiveRate);

                if (_isVideoPlaying)
                {
                    long currentMediaFrame = CurrentFrameIndex;
                    // During a drag the cache worker starts only the current generation's output.
                    StartAudioCacheFromFrame(currentMediaFrame, _audioFps, effectiveRate,
                        keepPlaying: !waitForBuffer, waitForPreviousCache: waitForBuffer,
                        continuousForward: continuousForward);
                    if (!waitForBuffer) return;
                    bool audioReady = WaitForAudioBuffer(currentMediaFrame, _audioFps, effectiveRate, 1000);
                    if (PlaybackDiagnostics.Enabled)
                        Debug.WriteLine($"[AudioRateReady] rate={effectiveRate} frame={currentMediaFrame} ready={audioReady} generation={_audioCacheGeneration} cacheTask={_audioCacheTask?.Status}");
                    PlayWaveOutIfCurrent(_waveOut, _audioCacheGeneration);
                }

                return;
            }

            if (_slidingAudioProvider != null)
                _slidingAudioProvider.PlaybackRate = GetReverseAudioProviderRate(effectiveRate);

            if (_isVideoPlaying)
            {
                long currentMediaFrame = CurrentFrameIndex;
                if (_videoRate < 0 && _slidingAudioProvider != null && _reverseSegment != null &&
                    Math.Abs(_reverseSegment.Rate - effectiveRate) > 0.001f)
                {
                    StartReverseRateChange(currentMediaFrame, _audioFps, effectiveRate);
                    return;
                }
                StartAudioCacheFromFrame(currentMediaFrame, _audioFps, effectiveRate,
                    keepPlaying: true, waitForPreviousCache: waitForBuffer);
                if (!waitForBuffer) return;
                WaitForAudioBuffer(currentMediaFrame, _audioFps, effectiveRate, 1000);
                PlayWaveOutIfCurrent(_waveOut, _audioCacheGeneration);
            }
        }

        private void StartReverseRateChange(long frameIndex, double fps, float rate)
        {
            lock (_audioCacheLock)
            {
                if (string.IsNullOrEmpty(CurrentPath) || _slidingAudioProvider == null)
                    return;

                _reverseRateChangeCts?.Cancel();
                _reverseRateChangeCts = new CancellationTokenSource();
                // A previous prepend can hold the FFmpeg decoder lock for a long
                // window. It is obsolete once the playback rate changes.
                _audioCacheCts?.Cancel();
                CancellationToken token = _reverseRateChangeCts.Token;
                int changeGeneration = ++_reverseRateChangeGeneration;
                int audioGeneration = _audioCacheGeneration;
                string path = CurrentPath;
                long initialFrames = FrameFromTimeMs(12000, fps);
                long startFrame = Math.Max(0, frameIndex - Math.Min(GetReverseAudioSegmentFrames(rate, fps), initialFrames) + 1);
                int maxDurationMs = (int)Math.Ceiling((frameIndex - startFrame + 1) * 1000.0 / Math.Max(1.0, fps)) + 500;
                int channels = Math.Clamp(_pcmOutputChannels > 0 ? _pcmOutputChannels : CurrentAudioCount, 1, ChannelMask.Length);

                // Keep the current output alive at the new transport speed while
                // FFmpeg prepares pitch-preserved audio for the new rate.
                _slidingAudioProvider.PlaybackRate = (float)(-Math.Abs(rate) / Math.Max(1.0, Math.Abs(_reverseSegment!.Rate)));
                _slidingAudioProvider.SeekFrame(frameIndex, fps);

                _reverseRateChangeTask = Task.Factory.StartNew(() =>
                {
                    var handoffClock = Stopwatch.StartNew();
                    double tempoRate = GetReverseAudioTempoRate(rate);
                    byte[] pcm = DecodePcmCacheBytes(path, startFrame, fps, token, maxDurationMs,
                        clearMeterSamples: false, audioTempoRate: (float)tempoRate);
                    if (token.IsCancellationRequested || pcm.Length == 0)
                        return;

                    var provider = new SlidingPcmAudioProvider(channels, _audioSampleRate)
                    {
                        Mask = ChannelMask,
                        PlaybackRate = GetReverseAudioProviderRate(rate)
                    };
                    provider.ResetWindow(startFrame, fps, pcm, tempoRate);

                    lock (_audioCacheLock)
                    {
                        if (token.IsCancellationRequested || changeGeneration != _reverseRateChangeGeneration ||
                            audioGeneration != _audioCacheGeneration || Math.Abs(_videoRate - rate) > 0.001f)
                            return;

                        long currentFrame = CurrentFrameIndex;
                        if (PlaybackDiagnostics.Enabled)
                            Debug.WriteLine($"[ReverseAudioHandoff] rate={rate} requestedFrame={frameIndex} currentFrame={currentFrame} startFrame={startFrame} pcmBytes={pcm.Length} elapsedMs={handoffClock.ElapsedMilliseconds} hasBuffer={provider.IsReverseFrameDataAvailable(currentFrame, fps, 250)}");
                        provider.SeekFrame(currentFrame, fps);
                        StopWaveOutForReposition();
                        _slidingAudioProvider = provider;
                        _reverseSegment = new ReversePlaybackSegment
                        {
                            StartFrame = startFrame,
                            EndFrame = frameIndex,
                            Rate = rate
                        };
                        _audioCacheCts?.Dispose();
                        _audioCacheCts = new CancellationTokenSource();
                        _audioCacheTask = null;
                        _audioCacheGeneration++;
                        if (_isVideoPlaying)
                            PlayWaveOutIfCurrent(_waveOut, _audioCacheGeneration);
                    }
                }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
        }

        private void SetVideoRateCore(float rate, bool updateAudio = true)
        {
            float previousRate = _videoRate;
            if (PlaybackDiagnostics.Enabled)
                Debug.WriteLine($"[RateSwitch] from={previousRate} to={rate} frame={CurrentFrameIndex} videoStalled={_isPlaybackStalledForVideo} audioStalled={_isPlaybackStalledForAudio}");
            _requestedVideoRate = rate == 0 ? 1.0f : rate;
            _videoRate = NormalizePlaybackRate(_requestedVideoRate);
            if (_videoRate >= 0)
                _waitingForReverseStartup = false;
            else if (previousRate >= 0 && _isVideoPlaying)
                _waitingForReverseStartup = true;
            if (_waitingForReverseStartup)
            {
                _isPlaybackStalledForVideo = true;
                _isPlaybackStalledForAudio = false;
                _playbackClock.Stop();
                StopWaveOutForReposition();
            }
            if (updateAudio) SetAudioRate(_videoRate);
            ResetMediaClock(_currentFrameIndex);
            if (Math.Sign(previousRate) != Math.Sign(_videoRate) ||
                (previousRate >= 16.0f) != (_videoRate >= 16.0f) ||
                (previousRate >= 4.0f) != (_videoRate >= 4.0f))
                EnsureVideoDecoderNearCurrentFrame(forceRestart: true);
        }

        private bool CanReuseForwardAudioCache(long frameIndex, float rate)
        {
            if (_fileAudioProvider == null ||
                Math.Abs(_forwardAudioCacheRate - rate) > 0.001f)
                return false;

            // A small reserve is not a reason to discard already decoded PCM.
            if (_fileAudioProvider.IsFrameDataAvailable(frameIndex, _audioFps, 0))
                return true;

            // Keep the writer when playback has just reached its current tail.
            // A seek outside this nearby range still creates a cache at the new position.
            return _audioCacheTask != null && !_audioCacheTask.IsCompleted &&
                   _fileAudioProvider.IsNearGrowingCacheTail(frameIndex, _audioFps, AudioStallResumeBufferMs);
        }
        private void AdvanceVideoCore(int elapsedMs)
        {
            if (!_isVideoPlaying || _totalVideoFrames <= 0) return;

            long advanceStart = Stopwatch.GetTimestamp();

            if (_isPlaybackStalledForVideo)
            {
                EnsureVideoDecoderNearCurrentFrame();
                EnsureAudioCacheForCurrentFrame();
                ResumePlaybackAfterVideoBufferIfReady();
                LogVideoBufferStatus();
                return;
            }
            if (_isPlaybackStalledForAudio)
            {
                EnsureVideoDecoderNearCurrentFrame();
                EnsureAudioCacheForCurrentFrame();
                ResumePlaybackAfterAudioBufferIfReady();
                LogVideoBufferStatus();
                return;
            }

            if (_presentedEpoch != Interlocked.Read(ref _presentationEpoch) || _presentedFrame != _currentFrameIndex)
                return;

            long targetFrame;
            lock (_mediaClockGate)
            {
                double elapsed = GetMasterClockElapsedMs();
                long distance = (long)Math.Floor(elapsed * DisplayFps * Math.Abs(_videoRate) / 1000.0);
                targetFrame = _videoRate >= 0
                    ? Math.Min(TotalDisplayUnits - 1, _audioClockStartFrame + distance)
                    : Math.Max(0, _playbackStartFrame - distance);
            }
            long clockDistance = (_videoRate >= 0 ? 1 : -1) * (targetFrame - _currentFrameIndex);
            long clockEpoch = Interlocked.Read(ref _presentationEpoch);
            if (_presentationLagEpoch != clockEpoch)
            {
                _presentationLagEpoch = clockEpoch;
                _presentationLagStarted = 0;
            }
            if (clockDistance <= 0)
            {
                _presentationLagStarted = 0;
                return;
            }
            // Allow a short presentation delay to catch up one picture at a time.
            // A fixed two-picture limit is only about 8 ms at 8x and needlessly
            // stops/reseeks otherwise-ready audio after an ordinary GPU hiccup.
            double presentationLagMs = clockDistance * 1000.0 / (DisplayFps * Math.Abs(_videoRate));
            if (presentationLagMs > 100)
            {
                // A single scheduler/GPU stall is recoverable without stopping
                // audio. Require sustained lag while sequential frames catch up.
                if (_presentationLagStarted == 0)
                    _presentationLagStarted = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(_presentationLagStarted).TotalMilliseconds >= 500)
                {
                    if (PlaybackDiagnostics.Enabled)
                        Debug.WriteLine($"[VideoClockLag] frame={_currentFrameIndex} behindFrames={clockDistance} lagMs={presentationLagMs:0.0} sustainedMs={Stopwatch.GetElapsedTime(_presentationLagStarted).TotalMilliseconds:0.0} rate={_videoRate:0.###}");
                    _presentationLagStarted = 0;
                    StallPlaybackForVideoBuffer();
                    return;
                }
            }
            else
                _presentationLagStarted = 0;
            targetFrame = Math.Clamp(_currentFrameIndex + (_videoRate >= 0 ? 1 : -1), 0, TotalDisplayUnits - 1);
            long clockEnd = Stopwatch.GetTimestamp();

            if (HasAudioUnderrun())
            {
                StallPlaybackForAudioBuffer();
                EnsureVideoDecoderNearCurrentFrame();
                EnsureAudioCacheForCurrentFrame();
                LogVideoBufferStatus();
                return;
            }
            long audioCheckEnd = Stopwatch.GetTimestamp();

            bool frameCached = IsVideoFrameCached(targetFrame);
            long cacheCheckEnd = Stopwatch.GetTimestamp();
            if (frameCached)
            {
                _currentFrameIndex = targetFrame;
                TrimForwardVideoCacheTail();
            }
            else
            {
                StallPlaybackForVideoBuffer();
            }
            long trimEnd = Stopwatch.GetTimestamp();

            EnsureVideoDecoderNearCurrentFrame();
            long decoderEnd = Stopwatch.GetTimestamp();
            EnsureAudioCacheForCurrentFrame();
            long audioCacheEnd = Stopwatch.GetTimestamp();
            LogVideoBufferStatus();
            long logEnd = Stopwatch.GetTimestamp();

            if (PlaybackDiagnostics.Enabled && Stopwatch.GetElapsedTime(advanceStart, logEnd).TotalMilliseconds >= 50)
            {
                Debug.WriteLine(
                    $"[VideoAdvanceSlow] totalMs={Stopwatch.GetElapsedTime(advanceStart, logEnd).TotalMilliseconds:0.0} " +
                    $"clockMs={Stopwatch.GetElapsedTime(advanceStart, clockEnd).TotalMilliseconds:0.0} " +
                    $"audioCheckMs={Stopwatch.GetElapsedTime(clockEnd, audioCheckEnd).TotalMilliseconds:0.0} " +
                    $"cacheCheckMs={Stopwatch.GetElapsedTime(audioCheckEnd, cacheCheckEnd).TotalMilliseconds:0.0} " +
                    $"trimMs={Stopwatch.GetElapsedTime(cacheCheckEnd, trimEnd).TotalMilliseconds:0.0} " +
                    $"decoderMs={Stopwatch.GetElapsedTime(trimEnd, decoderEnd).TotalMilliseconds:0.0} " +
                    $"audioCacheMs={Stopwatch.GetElapsedTime(decoderEnd, audioCacheEnd).TotalMilliseconds:0.0} " +
                    $"logMs={Stopwatch.GetElapsedTime(audioCacheEnd, logEnd).TotalMilliseconds:0.0} " +
                    $"current={_currentFrameIndex} target={targetFrame} rate={_videoRate:0.###}");
            }

            if ((_videoRate < 0 && _currentFrameIndex == 0) ||
                (_videoRate > 0 && _currentFrameIndex == TotalDisplayUnits - 1))
                Pause();
        }

        private bool IsVideoFrameCached(long frameIndex)
        {
            lock (_videoCacheLock)
                return HasPlaybackVideoFrameLocked(frameIndex);
        }

        private void TrimForwardVideoCacheTail()
        {
            if (_videoRate < 0)
                return;

            List<long>? staleFrameIndexes = null;
            List<VideoFrameData>? framesToRelease = null;

            lock (_videoCacheLock)
            {
                long keepFromFrame = Math.Max(0, _currentFrameIndex - (ForwardVideoCacheTailFrames * DisplayUnitsPerFrame));
                foreach (long index in _videoFrameCache.Keys)
                {
                    if (index >= keepFromFrame || index == _displayedVideoFrameIndex)
                        continue;

                    staleFrameIndexes ??= new List<long>();
                    staleFrameIndexes.Add(index);
                }

                if (staleFrameIndexes != null)
                {
                    framesToRelease = new List<VideoFrameData>(staleFrameIndexes.Count);
                    foreach (long frameIndex in staleFrameIndexes)
                    {
                        if (_videoFrameCache.Remove(frameIndex, out var oldFrame))
                            framesToRelease.Add(oldFrame);
                    }
                }
            }

            ReleaseVideoFrames(framesToRelease);
        }

        private void StallPlaybackForVideoBuffer()
        {
            if (_isPlaybackStalledForVideo)
                return;

            _isPlaybackStalledForVideo = true;
            _isPlaybackStalledForAudio = false;
            _playbackStartFrame = _currentFrameIndex;
            _playbackClock.Stop();
            StopWaveOutForReposition();
            // Let the active decoder fill the buffer without seeking back and
            // decoding the same GOP again. Start a window only if it has ended.
            EnsureVideoDecoderNearCurrentFrame();
        }

        private void StallPlaybackForAudioBuffer()
        {
            if (_isPlaybackStalledForAudio)
                return;

            _isPlaybackStalledForAudio = true;
            _isPlaybackStalledForVideo = false;
            _playbackStartFrame = _currentFrameIndex;
            _playbackClock.Stop();
            StopWaveOutForReposition();
        }

        private void ResumePlaybackAfterVideoBufferIfReady()
        {
            if (!HasVideoStallResumeBuffer())
                return;

            // The UI timer calls this method. Keep the transport stopped until
            // audio is ready instead of blocking the UI thread for up to 1 s.
            if (!HasAudioPlaybackBuffer(CurrentFrameIndex, AudioStallResumeBufferMs))
                return;

            SeekAudioByFrame(CurrentFrameIndex, _audioFps);
            if (!PlayWaveOutIfCurrent(_waveOut, _audioCacheGeneration, allowStalled: true))
                ResetMediaClock(_currentFrameIndex);
            _isPlaybackStalledForVideo = false;
            _waitingForReverseStartup = false;
            EnsureVideoDecoderNearCurrentFrame();
        }

        private void ResumePlaybackAfterAudioBufferIfReady()
        {
            if (!HasAudioPlaybackBuffer(CurrentFrameIndex, AudioStallResumeBufferMs))
                return;
            if (!IsVideoFrameCached(_currentFrameIndex))
                return;

            SeekAudioByFrame(CurrentFrameIndex, _audioFps);
            if (!PlayWaveOutIfCurrent(_waveOut, _audioCacheGeneration, allowStalled: true))
                ResetMediaClock(_currentFrameIndex);
            _isPlaybackStalledForAudio = false;
        }

        private bool HasAudioUnderrun()
        {
            bool underrun = _videoRate >= 0 && _fileAudioProvider?.ConsumeUnderrun() == true;
            if (underrun && PlaybackDiagnostics.Enabled)
                Debug.WriteLine($"[AudioUnderrun] frame={_currentFrameIndex} rate={_videoRate:0.###}");
            return underrun;
        }

        private bool HasAudioPlaybackBuffer(long frameIndex, int requiredAheadMs)
        {
            if (_videoRate < 0)
                return CurrentAudioCount <= 0 ||
                    (_slidingAudioProvider != null && _slidingAudioProvider.IsReverseFrameDataAvailable(frameIndex, _audioFps, 250));
            if (CurrentAudioCount <= 0)
                return true;

            return _fileAudioProvider != null &&
                   _fileAudioProvider.IsFrameDataAvailable(frameIndex, _audioFps, requiredAheadMs);
        }

        private bool HasVideoStallResumeBuffer()
        {
            lock (_videoCacheLock)
            {
                long continuousFrame = GetContinuousCachedFrameLimit(_currentFrameIndex, _videoRate >= 0);
                if (continuousFrame < 0)
                    return false;

                int requiredFrames = GetVideoStallResumeBufferFrames();
                if (_waitingForReverseStartup)
                    requiredFrames = (int)Math.Min(_currentFrameIndex,
                        GetReverseStartupVideoBufferFramesForRate(_videoRate) * DisplayUnitsPerFrame - 1);
                if (_videoRate >= 0)
                    return continuousFrame - _currentFrameIndex >=
                        Math.Min(requiredFrames, Math.Max(0, TotalDisplayUnits - 1 - _currentFrameIndex));

                return _currentFrameIndex - continuousFrame >= requiredFrames;
            }
        }

        private int GetVideoStallResumeBufferFrames()
        {
            double rate = Math.Max(1.0, Math.Abs(_videoRate));
            int requestedFrames = (int)Math.Ceiling(DisplayFps * rate * VideoStallResumeBufferSeconds);
            return Math.Clamp(requestedFrames, 3, GetMaxCachedVideoFramesForRate(_videoRate) / 2);
        }

        private void LogVideoBufferStatus()
        {
            if (!PlaybackDiagnostics.Enabled)
                return;

            if (_videoStatusLogClock.ElapsedMilliseconds < 1000)
                return;

            _videoStatusLogClock.Restart();

            long currentFrame;
            long minCachedFrame = -1;
            long maxCachedFrame = -1;
            int cacheCount;
            long displayFrame;
            bool exactFrameCached;
            long continuousFrame = -1;
            lock (_videoCacheLock)
            {
                currentFrame = _currentFrameIndex;
                displayFrame = _displayedVideoFrameIndex;
                exactFrameCached = _videoFrameCache.ContainsKey(currentFrame);
                cacheCount = _videoFrameCache.Count;
                if (cacheCount > 0)
                {
                    minCachedFrame = _videoFrameCache.Keys.Min();
                    maxCachedFrame = _videoFrameCache.Keys.Max();
                    continuousFrame = GetContinuousCachedFrameLimit(currentFrame, _videoRate >= 0);
                }
            }

            long cacheAhead = maxCachedFrame >= 0 ? maxCachedFrame - currentFrame : -1;
            long continuousAhead = continuousFrame >= 0
                ? (_videoRate >= 0 ? continuousFrame - currentFrame : currentFrame - continuousFrame)
                : -1;
            string taskStatus = _videoDecodeTask?.Status.ToString() ?? "null";
            bool taskCompleted = _videoDecodeTask?.IsCompleted ?? true;

            Debug.WriteLine(
                $"[VideoBuffer] current={currentFrame} display={displayFrame} exactCached={exactFrameCached} " +
                $"cache={minCachedFrame}-{maxCachedFrame} ahead={cacheAhead} continuous={continuousAhead} " +
                $"continuousEnd={continuousFrame} count={cacheCount} " +
                $"decodeTask={taskStatus} completed={taskCompleted} rate={_videoRate:0.###}");
        }

        private void SeekVideoByFrameCore(long frameIndex)
        {
            if (_totalVideoFrames <= 0) return;
            ClearFrameAudioPeaks();
            _currentFrameIndex = DisplayIndexFromMediaFrame(ClampFrameIndex(frameIndex));
            ResetMediaClock(_currentFrameIndex);
            EnsureVideoDecoderNearCurrentFrame(forceRestart: true);
        }

        private void EnsureVideoDecoderNearCurrentFrameCore(bool forceRestart = false)
        {
            if (_disposed || string.IsNullOrEmpty(CurrentPath)) return;

            if (!forceRestart && _videoDecodeTask != null && !_videoDecodeTask.IsCompleted)
                return;

            long minCachedFrame = -1;
            long maxCachedFrame = -1;
            long continuousCachedFrame = -1;
            bool restartLaggingDecoder = false;
            lock (_videoCacheLock)
            {
                if (_videoFrameCache.Count > 0)
                {
                    minCachedFrame = _videoFrameCache.Keys.Min();
                    maxCachedFrame = _videoFrameCache.Keys.Max();
                }

                if (!forceRestart && _videoFrameCache.ContainsKey(_currentFrameIndex))
                {
                    continuousCachedFrame = GetContinuousCachedFrameLimit(_currentFrameIndex, _videoRate >= 0);
                    if (_videoRate >= 0)
                    {
                        if (continuousCachedFrame >= 0 &&
                            continuousCachedFrame - _currentFrameIndex > GetRequiredVideoBufferFramesForRate(_videoRate) * DisplayUnitsPerFrame)
                        {
                            return;
                        }
                    }
                    else if (continuousCachedFrame >= 0 &&
                             _currentFrameIndex - continuousCachedFrame > GetReverseVideoPreloadLowWaterFrames() * DisplayUnitsPerFrame)
                    {
                        return;
                    }
                }

                restartLaggingDecoder = _videoRate >= 0
                    ? maxCachedFrame >= 0 && _currentFrameIndex > maxCachedFrame + VideoDecoderRestartGapFrames
                    : continuousCachedFrame >= 0 && _currentFrameIndex < continuousCachedFrame - VideoDecoderRestartGapFrames;
            }

            if (!forceRestart &&
                restartLaggingDecoder &&
                Math.Abs(_videoRate) <= 1.0f)
            {
                return;
            }

            _videoCts?.Cancel();
            //_videoCts?.Dispose();
            _videoCts = new CancellationTokenSource();
            long startFrame;
            long? endFrameExclusive = null;
            if (_videoRate < 0)
            {
                int reverseWindowFrames = Math.Min(ReverseVideoDecodeWindowFrames * DisplayUnitsPerFrame, GetMaxCachedVideoFramesForRate(_videoRate));
                long windowEndDisplayIndex = _currentFrameIndex;
                if (_videoRate <= -8.0f && !forceRestart && continuousCachedFrame >= 0)
                {
                    // Extend immediately before the connected cache, rather than
                    // decoding a mostly overlapping window around the playhead.
                    windowEndDisplayIndex = Math.Max(0, continuousCachedFrame - 1);
                    long bufferedFrames = _currentFrameIndex - continuousCachedFrame + 1;
                    int room = (int)Math.Max(32, GetMaxCachedVideoFramesForRate(_videoRate) - bufferedFrames - 16);
                    reverseWindowFrames = Math.Min(reverseWindowFrames, room);
                }
                long startDisplayIndex = Math.Max(0, windowEndDisplayIndex - reverseWindowFrames + 1);
                startFrame = MediaFrameFromDisplayIndex(startDisplayIndex);
                // Deinterlacing needs following frames at the window boundary to emit the last requested frame.
                endFrameExclusive = Math.Min(_totalVideoFrames, MediaFrameFromDisplayIndex(windowEndDisplayIndex) + 3);
                if (PlaybackDiagnostics.Enabled && _videoRate <= -8.0f)
                    Debug.WriteLine($"[ReverseVideoWindow] current={_currentFrameIndex} continuousEnd={continuousCachedFrame} start={startFrame} endExclusive={endFrameExclusive} frames={reverseWindowFrames} forced={forceRestart}");
            }
            else
            {
                long forwardCacheEnd = continuousCachedFrame >= _currentFrameIndex
                    ? continuousCachedFrame
                    : maxCachedFrame;

                long startDisplayIndex = forceRestart || restartLaggingDecoder || forwardCacheEnd < _currentFrameIndex
                    ? _currentFrameIndex
                    : Math.Min(TotalDisplayUnits - 1, forwardCacheEnd + 1);
                startFrame = MediaFrameFromDisplayIndex(startDisplayIndex);
                endFrameExclusive = null;
            }
            var token = _videoCts.Token;
            int decodeGeneration = Interlocked.Increment(ref _videoDecodeGeneration);
            _videoDecodeRestartClock.Restart();
            _videoDecodeTask = Task.Factory.StartNew(
                () => DecodeVideoFrameWindow(CurrentPath, startFrame, decodeGeneration, token, endFrameExclusive),
                token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        private int GetReverseVideoPreloadLowWaterFrames()
        {
            if (_videoRate <= -8.0f)
                return DisplayFramesToMediaFrames(GetMaxCachedVideoFramesForRate(_videoRate) * 2 / 3);
            return GetReverseStartupVideoBufferFramesForRate(_videoRate);
        }

        public void Seek(long timeMs)
        {
            long frame = FrameFromTimeMs(timeMs, _audioFps);
            SeekVideoByFrame(frame);
            SeekAudioByFrame(frame, _audioFps);
        }

        public void SeekAudio(long timeMs)
        {
            SeekAudioByFrame(FrameFromTimeMs(timeMs, _audioFps), _audioFps);
        }

        private void SeekAudioByFrameCore(long frameIndex, double fps, bool waitForPreviousCache = true)
        {
            frameIndex = ClampFrameIndex(frameIndex);
            bool hasData = _videoRate < 0
                ? (_reverseSegment != null &&
                   _reverseSegment.Contains(frameIndex, _videoRate) &&
                   (_slidingAudioProvider != null &&
                     _slidingAudioProvider.IsReverseFrameDataAvailable(frameIndex, fps, 250)))
                : (_fileAudioProvider != null &&
                   Math.Abs(_forwardAudioCacheRate - _videoRate) <= 0.001f &&
                   (_isVideoPlaying || _fileAudioProvider.IsCompleteFrameDataAvailable(Math.Max(0, frameIndex - 1), fps)) &&
                   _fileAudioProvider.IsFrameDataAvailable(frameIndex, fps));

            if (!hasData)
            {
                StartAudioCacheFromFrame(
                    _videoRate >= 0 && !_isVideoPlaying ? Math.Max(0, frameIndex - 1) : frameIndex,
                    fps,
                    Math.Abs(_videoRate) > 0 ? _videoRate : 1.0f,
                    _isVideoPlaying,
                    waitForPreviousCache);
                // Keep the preceding frame for the paused meter, while actual
                // playback still starts at the requested seek position.
                if (_videoRate >= 0)
                    _fileAudioProvider?.SeekFrame(frameIndex, fps);
                return;
            }

            if (_videoRate < 0)
            {
                _slidingAudioProvider?.SeekFrame(frameIndex, fps);
            }
            else
                _fileAudioProvider?.SeekFrame(frameIndex, fps);
        }

        public Task PlayFrameAudioAsync(long frameIndex, double fps)
        {
            return Task.Run(() =>
            {
                if (fps <= 0) fps = CurrentFps;
                frameIndex = ClampFrameIndex(frameIndex);
                long displayFrameIndex = frameIndex;
                // The displayed timecode is the end of the inspected audio
                // interval: display N plays [N-1, N), in either step direction.
                if (displayFrameIndex == 0)
                {
                    StopFrameAudioOutput();
                    lock (_lastFrameAudioPeaksLock)
                    {
                        Array.Clear(_lastFrameAudioPeaks, 0, _lastFrameAudioPeaks.Length);
                        _lastFrameAudioPeakFrame = displayFrameIndex;
                    }
                    return;
                }
                frameIndex = displayFrameIndex - 1;

                float previousRate = _videoRate;
                bool wasPlaying = _isVideoPlaying;

                _isVideoPlaying = false;
                _playbackClock.Stop();
                _videoRate = 1.0f;
                try
                {
                    if (_fileAudioProvider == null ||
                        Math.Abs(_forwardAudioCacheRate - 1.0f) > 0.001f ||
                        !_fileAudioProvider.IsCompleteFrameDataAvailable(frameIndex, fps))
                    {
                        StartAudioCacheFromFrame(frameIndex, fps, 1.0f, false);
                    }

                    if (WaitForFrameAudioBuffer(frameIndex, fps, 3000))
                    {
                        byte[]? framePcm = _fileAudioProvider?.ReadFrameStereoPcm(frameIndex, fps, ChannelMask);
                        if (framePcm is { Length: > 0 })
                        {
                            CaptureFrameAudioPeaks(frameIndex, fps, displayFrameIndex);
                            PlayOneShotFrameAudio(framePcm);
                        }
                    }
                    else if (PlaybackDiagnostics.Enabled)
                        Debug.WriteLine($"[FrameAudioNotReady] frame={frameIndex} fps={fps:0.###} generation={_audioCacheGeneration} cacheTask={_audioCacheTask?.Status}");

                    _fileAudioProvider?.SeekFrame(frameIndex, fps);
                }
                finally
                {
                    _videoRate = previousRate;
                    _isVideoPlaying = wasPlaying;
                }
            });
        }

        private void PlayOneShotFrameAudio(byte[] framePcm)
        {
            int sampleRate = _audioSampleRate > 0 ? _audioSampleRate : 48000;
            int frameMs = Math.Max(1, (int)Math.Ceiling(framePcm.Length * 1000.0 / Math.Max(1, sampleRate * 4)));

            lock (_frameAudioLock)
            {
                if (_frameAudioOut == null ||
                    _frameAudioProvider == null ||
                    _frameAudioSampleRate != sampleRate)
                {
                    DisposeFrameAudioOutputLocked();
                    _frameAudioProvider = new BufferedWaveProvider(new WaveFormat(sampleRate, 16, 2))
                    {
                        BufferDuration = TimeSpan.FromMilliseconds(250),
                        DiscardOnBufferOverflow = true,
                        ReadFully = true
                    };
                    _frameAudioOut = new WaveOutEvent
                    {
                        DesiredLatency = 40,
                        NumberOfBuffers = 2
                    };
                    _frameAudioOut.Init(_frameAudioProvider);
                    _frameAudioOut.Play();
                    _frameAudioSampleRate = sampleRate;
                }

                _frameAudioProvider.ClearBuffer();
                _frameAudioProvider.AddSamples(framePcm, 0, framePcm.Length);
                if (_frameAudioOut.PlaybackState != PlaybackState.Playing)
                    _frameAudioOut.Play();
            }

            Thread.Sleep(frameMs);
        }

        private void StopFrameAudioOutput()
        {
            lock (_frameAudioLock)
                DisposeFrameAudioOutputLocked();
        }

        private void DisposeFrameAudioOutputLocked()
        {
            try { _frameAudioOut?.Stop(); } catch { }
            try { _frameAudioOut?.Dispose(); } catch { }
            _frameAudioOut = null;
            _frameAudioProvider = null;
            _frameAudioSampleRate = 0;
        }

        private void CaptureFrameAudioPeaks(long frameIndex, double fps, long displayFrameIndex)
        {
            lock (_lastFrameAudioPeaksLock)
            {
                Array.Clear(_lastFrameAudioPeaks, 0, _lastFrameAudioPeaks.Length);

                if (_fileAudioProvider != null)
                {
                    for (int channel = 0; channel < _lastFrameAudioPeaks.Length; channel++)
                        _lastFrameAudioPeaks[channel] = _fileAudioProvider.GetChannelPeakAtFrame(frameIndex, fps, channel);
                }

                _lastFrameAudioPeakFrame = displayFrameIndex;
            }
        }

        private void ClearFrameAudioPeaks()
        {
            lock (_lastFrameAudioPeaksLock)
            {
                Array.Clear(_lastFrameAudioPeaks, 0, _lastFrameAudioPeaks.Length);
                _lastFrameAudioPeakFrame = -1;
            }
        }

        private bool WaitForFrameAudioBuffer(long frameIndex, double fps, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            frameIndex = ClampFrameIndex(frameIndex);

            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (_fileAudioProvider == null)
                    return false;

                if (_fileAudioProvider.IsCompleteFrameDataAvailable(frameIndex, fps))
                    return true;

                Thread.Sleep(20);
            }

            return false;
        }

        private long ClampFrameIndex(long frameIndex)
        {
            if (_totalVideoFrames <= 0)
                return Math.Max(0, frameIndex);

            return Math.Clamp(frameIndex, 0, _totalVideoFrames - 1);
        }

        private long ClampDisplayIndex(long displayIndex)
        {
            if (TotalDisplayUnits <= 0)
                return Math.Max(0, displayIndex);

            return Math.Clamp(displayIndex, 0, TotalDisplayUnits - 1);
        }

        private void EnsureAudioCacheForCurrentFrame()
        {
            if (_reverseRateChangeTask != null && !_reverseRateChangeTask.IsCompleted)
                return;

            if (_videoRate >= 0)
            {
                if (_fileAudioProvider != null || _audioCacheTask != null && !_audioCacheTask.IsCompleted)
                    return;

                StartAudioCacheFromFrame(CurrentFrameIndex, _audioFps, _videoRate, false);
                return;
            }

            if (_audioCacheTask != null && !_audioCacheTask.IsCompleted)
                return;

            if (_reverseSegment == null ||
                !_reverseSegment.Contains(CurrentFrameIndex, _videoRate) ||
                _slidingAudioProvider == null)
            {
                StartAudioCacheFromFrame(CurrentFrameIndex, _audioFps, _videoRate, _isVideoPlaying, waitForPreviousCache: false);
                return;
            }

            if (CurrentFrameIndex - _reverseSegment.StartFrame < GetReverseAudioPreloadFrames(_videoRate))
                StartReverseSlidingPrepend(CurrentFrameIndex, _audioFps, _videoRate);
        }
        // frameIndex = round(timeMs * fps / 1000)
        public static long FrameFromTimeMs(long timeMs, double fps)
        {
            if (timeMs < 0) timeMs = 0;
            if (fps <= 0) fps = 29.97;
            return (long)Math.Round(timeMs * fps / 1000.0);
        }
        // timeMs = round(frameIndex * 1000 / fps)
        public static long TimeMsFromFrame(long frameIndex, double fps)
        {
            if (frameIndex < 0) frameIndex = 0;
            if (fps <= 0) fps = 29.97;
            return (long)Math.Round(frameIndex * 1000.0 / fps);
        }
        private float CalculatePeakFromFrame(AVFrame* frame, int channel)
        {
            int channels = frame->ch_layout.nb_channels;
            if (channel < 0 || channel >= channels || frame->extended_data == null)
                return 0f;

            var format = (AVSampleFormat)frame->format;
            bool planar = ffmpeg.av_sample_fmt_is_planar(format) != 0;
            var packedFormat = ffmpeg.av_get_packed_sample_fmt(format);
            byte* data = frame->extended_data[planar ? channel : 0];
            if (data == null) return 0f;

            double peak = 0;
            for (int sample = 0; sample < frame->nb_samples; sample++)
            {
                int index = planar ? sample : sample * channels + channel;
                double value = packedFormat switch
                {
                    AVSampleFormat.AV_SAMPLE_FMT_U8 => (((byte*)data)[index] - 128) / 128.0,
                    AVSampleFormat.AV_SAMPLE_FMT_S16 => ((short*)data)[index] / 32768.0,
                    AVSampleFormat.AV_SAMPLE_FMT_S32 => ((int*)data)[index] / 2147483648.0,
                    AVSampleFormat.AV_SAMPLE_FMT_S64 => ((long*)data)[index] / 9223372036854775808.0,
                    AVSampleFormat.AV_SAMPLE_FMT_FLT => ((float*)data)[index],
                    AVSampleFormat.AV_SAMPLE_FMT_DBL => ((double*)data)[index],
                    _ => 0
                };
                if (double.IsFinite(value))
                    peak = Math.Max(peak, Math.Abs(value));
            }
            return (float)Math.Min(1, peak);
        }


        private void StopAudioBridgeCore()
        {
            Interlocked.Increment(ref _presentationEpoch);
            Task? cacheWriter = _audioCacheTask;
            _reverseRateChangeCts?.Cancel();
            _reverseRateChangeGeneration++;
            StopFrameAudioOutput();
            _isVideoPlaying = false;
            _isPlaybackStalledForVideo = false;
            _isPlaybackStalledForAudio = false;
            _playbackClock.Stop();
            _videoCts?.Cancel();
            _audioCacheCts?.Cancel();
            Interlocked.Increment(ref _videoDecodeGeneration);
            _audioCacheGeneration++;

            WaitForTaskQuietly(_videoDecodeTask, 500);
            WaitForTaskQuietly(_audioCacheTask, 500);
            WaitForTaskQuietly(_reverseRateChangeTask, 500);

            lock (_lock)
                _filterReady = false;

            lock (_audioCacheLock)
            {
                CloseOutput();

                _fileAudioProvider?.Dispose();
                _fileAudioProvider = null;
                _forwardAudioCacheRate = 1.0f;

                _slidingAudioProvider = null;
                _reverseSegment = null;
                _waveProvider?.ClearBuffer();

            }

            lock (_videoCacheLock)
            {
                ClearVideoFrameCacheLocked();
                _totalVideoFrames = 0;
            }

            CloseDecodeResources();


            _videoCts?.Dispose();
            _videoCts = null;
            _videoDecodeTask = null;

            _audioCacheCts?.Dispose();
            _audioCacheCts = null;
            _audioCacheTask = null;

            if (!string.IsNullOrEmpty(_pcmCachePath))
            {
                PcmCacheCleanup.DeleteAfterWriter(_pcmCachePath, cacheWriter);
                _pcmCachePath = null;
            }
        }

        private void CloseDecodeResources()
        {
            lock (_ffmpegResourceLock)
            {
                foreach (var decoder in _audioDecoders.Values)
                {
                    if (decoder.Ptr != null)
                    {
                        var p = decoder.Ptr;
                        ffmpeg.avcodec_free_context(&p);
                        decoder.Ptr = null;
                    }
                }

                _audioDecoders.Clear();

                if (_formatContext != null)
                {
                    var p = _formatContext;
                    ffmpeg.avformat_close_input(&p);
                    _formatContext = null;
                }

                ReleaseAudioFilterGraph();
            }
        }

        public void Dispose()
        {
            _disposed = true;
            StopAudioBridge();
        }
    }
}

