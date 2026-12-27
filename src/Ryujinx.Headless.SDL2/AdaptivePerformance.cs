using Ryujinx.Graphics.Gpu;
using Ryujinx.HLE.HOS.Services.SurfaceFlinger;
using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace Ryujinx.Headless.SDL2
{
    /// <summary>
    /// Meliora Adaptive Engine (Switchium-iOS tuned for iPhone 17 Pro Max 120 Hz ProMotion):
    /// closed-loop render scale controller + live frame-time percentile telemetry
    /// (p50, p95, 1% low FPS, active render scale) for the in-game Performance Overlay.
    ///
    /// Supports per-game profiles re-read on every <see cref="ResetSession"/>:
    /// - <c>balanced30</c>: 33.3 ms target (4 ticks @ 120 Hz), 48-frame window (~1.6s),
    ///   fast step-down (2 windows, 2.5s cooldown), floor 0.65x (or MELIORA_FLOOR).
    /// - <c>max60</c>: 16.7 ms target (2 ticks @ 120 Hz), 64-frame window (~1.07s),
    ///   fast step-down (2 windows, 2.0s cooldown), floor 0.50x handheld with smooth hysteresis step-up.
    /// - <c>default</c>: classic Meliora profile (96-frame window, 3 windows, 0.90x relative floor).
    /// </summary>
    public static class AdaptivePerformance
    {
        private const int MaxWindowSize = 96;
        private const int LiveWindowSize = 60;           // ~1s at 60 FPS / 2s at 30 FPS for live overlay stats
        private const int WarmupPresents = 90;           // shader cache load and first-frame spikes
        private const int WarmupMs = 5000;               // minimum wall-clock warmup
        private const double MedianTolerance = 1.05;     // sustained rate tolerance above target before acting
        private const int PassWindowsToStepUp = 5;       // smooth hysteresis before climbing back up
        private const int UpCooldownMs = 8000;           // max one up-step per 8s (prevents resolution jitter)
        private const float FloorFraction = 0.90f;       // default profile relative floor
        private const float AbsoluteFloor = 0.50f;
        private const float UpStep = 1.05f;
        private const double GpuBusyForDownStep = 0.72;  // GPU thread busy fraction that means GPU-bound
        private const double GpuBusyForUpStep = 0.50;    // don't climb while GPU thread is busier than this
        private const double GpuIdleForCpuBoundLog = 0.35;
        private const long UpStepMinAvailableBytes = 384L * 1024 * 1024;
        private const double MaxSampleMs = 100.0;
        private const int LogEveryWindows = 6;

        private static readonly double[] _intervals = new double[MaxWindowSize];
        private static readonly double[] _liveRing = new double[LiveWindowSize];

        private static bool _announced;
        private static bool _enabledCache;
        private static long _enabledCacheMs;

        private static long _lastIterationTicks = -1;
        private static long _lastPresentTicks = -1;
        private static long _sessionStartMs = -1;

        private static int _windowIndex;
        private static int _windowCount;
        private static int _warmupPresentsLeft = WarmupPresents;
        private static long _busyTicks;
        private static long _wallTicks;

        private static int _failStreak;
        private static int _passStreak;
        private static long _lastStepMs;
        private static long _lastCpuBoundLogMs;

        private static float _startScale = -1f;
        private static float _scale = -1f;

        // Per-session profile parameters (re-read on ResetSession so per-game presets apply without app restart).
        private static float _floorOverride;
        private static int _activeWindowSize = MaxWindowSize;
        private static int _failWindowsToStepDown = 3;
        private static int _downCooldownMs = 5000;
        private static float _downStep = 0.95f;
        private static string _activeProfileName = "default";

        // Live telemetry ring & atomically published stats read by Swift PerformanceOverlay.
        private static int _liveRingWriteIdx;
        private static int _liveRingCount;
        private static int _liveSamplesSinceUpdate;
        private static int _liveP50Bits;
        private static int _liveP95Bits;
        private static int _liveOnePercentLowFpsBits;

        public static float LiveP50Ms => BitConverter.Int32BitsToSingle(Volatile.Read(ref _liveP50Bits));
        public static float LiveP95Ms => BitConverter.Int32BitsToSingle(Volatile.Read(ref _liveP95Bits));
        public static float LiveOnePercentLowFps => BitConverter.Int32BitsToSingle(Volatile.Read(ref _liveOnePercentLowFpsBits));
        public static float LiveResScale => GraphicsConfig.ResScale;

        public static void ResetSession()
        {
            _announced = false;
            _lastIterationTicks = -1;
            _lastPresentTicks = -1;
            _sessionStartMs = -1;
            _windowIndex = 0;
            _windowCount = 0;
            _warmupPresentsLeft = WarmupPresents;
            _busyTicks = 0;
            _wallTicks = 0;
            _failStreak = 0;
            _passStreak = 0;
            _lastStepMs = 0;
            _lastCpuBoundLogMs = 0;
            _startScale = -1f;
            _scale = -1f;

            _liveRingWriteIdx = 0;
            _liveRingCount = 0;
            _liveSamplesSinceUpdate = 0;
            Volatile.Write(ref _liveP50Bits, 0);
            Volatile.Write(ref _liveP95Bits, 0);
            Volatile.Write(ref _liveOnePercentLowFpsBits, 0);

            ReloadProfileFromEnvironment();
        }

        private static void ReloadProfileFromEnvironment()
        {
            _floorOverride = ParseFloorOverride();
            string profile = (Environment.GetEnvironmentVariable("MELIORA_ADAPTIVE_PROFILE") ?? "default").Trim().ToLowerInvariant();

            switch (profile)
            {
                case "balanced30":
                    _activeProfileName = "balanced30";
                    _activeWindowSize = 48;          // ~1.6s at 30 FPS
                    _failWindowsToStepDown = 2;      // ~3.2s fast reaction
                    _downCooldownMs = 2500;
                    _downStep = 0.93f;
                    if (_floorOverride <= 0f)
                    {
                        _floorOverride = 0.65f;
                    }
                    break;

                case "max60":
                    _activeProfileName = "max60";
                    _activeWindowSize = 64;          // ~1.07s at 60 FPS
                    _failWindowsToStepDown = 2;      // ~2.1s fast reaction for heavy 3D GPU bursts
                    _downCooldownMs = 2000;
                    _downStep = 0.92f;
                    if (_floorOverride <= 0f)
                    {
                        _floorOverride = AbsoluteFloor; // 0.50x handheld floor
                    }
                    break;

                default:
                    _activeProfileName = "default";
                    _activeWindowSize = MelioraFramePacing.TargetHz <= 30 ? 48 : MaxWindowSize;
                    _failWindowsToStepDown = 3;
                    _downCooldownMs = 5000;
                    _downStep = 0.95f;
                    break;
            }
        }

        private static float GetFloorScale(float startScale)
        {
            if (_floorOverride > 0f)
            {
                return Math.Max(AbsoluteFloor, Math.Min(_floorOverride, startScale));
            }

            return Math.Max(AbsoluteFloor, startScale * FloorFraction);
        }

        private static float ParseFloorOverride()
        {
            string raw = Environment.GetEnvironmentVariable("MELIORA_FLOOR");

            if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) &&
                value >= AbsoluteFloor && value <= 1f)
            {
                return value;
            }

            return 0f;
        }

        public static void OnIterationEnd(long fifoBusyTicks, int presented)
        {
            long nowTicks = Stopwatch.GetTimestamp();
            long nowMs = Environment.TickCount64;

            if (!_announced)
            {
                _announced = true;
                _enabledCache = Environment.GetEnvironmentVariable("MELIORA_ADAPTIVE") != "0";
                _enabledCacheMs = nowMs;

                Console.WriteLine($"[Meliora] adaptive: {(_enabledCache ? $"on (profile={_activeProfileName})" : "off (MELIORA_ADAPTIVE=0)")}");
            }

            if (nowMs - _enabledCacheMs >= 5000)
            {
                _enabledCache = Environment.GetEnvironmentVariable("MELIORA_ADAPTIVE") != "0";
                _enabledCacheMs = nowMs;
            }

            // Always update live frame-time telemetry for PerformanceOverlay even if adaptive scaling is disabled.
            if (presented > 0 && _lastPresentTicks > 0)
            {
                double intervalMs = Math.Min((nowTicks - _lastPresentTicks) / (double)Stopwatch.Frequency * 1000.0, MaxSampleMs);
                PushLiveTelemetrySample(intervalMs);
            }

            if (!_enabledCache)
            {
                if (presented > 0)
                {
                    _lastPresentTicks = nowTicks;
                }
                _lastIterationTicks = nowTicks;
                return;
            }

            if (_lastIterationTicks < 0)
            {
                _startScale = GraphicsConfig.ResScale;
                _scale = _startScale;
                _lastIterationTicks = nowTicks;
                _lastPresentTicks = presented > 0 ? nowTicks : -1;

                Console.WriteLine($"[Meliora] adaptive: start {_startScale:0.00}x, floor {GetFloorScale(_startScale):0.00}x, target {MelioraFramePacing.TargetHz} fps, profile={_activeProfileName}");

                return;
            }

            if (_sessionStartMs < 0)
            {
                _sessionStartMs = nowMs;
            }

            if (_warmupPresentsLeft > 0 || nowMs - _sessionStartMs < WarmupMs)
            {
                if (presented > 0)
                {
                    _warmupPresentsLeft -= presented;
                    _lastPresentTicks = nowTicks;
                }

                _lastIterationTicks = nowTicks;
                return;
            }

            long wallDelta = Math.Max(0, nowTicks - _lastIterationTicks);
            _wallTicks += wallDelta;
            _busyTicks += Math.Clamp(fifoBusyTicks, 0, wallDelta);

            if (presented > 0)
            {
                long lastPresent = _lastPresentTicks > 0 ? _lastPresentTicks : nowTicks;

                for (int i = 0; i < presented; i++)
                {
                    long intervalTicks = i == 0 ? nowTicks - lastPresent : 0;
                    PushInterval(intervalTicks);
                }

                _lastPresentTicks = nowTicks;
            }

            _lastIterationTicks = nowTicks;

            if (_windowIndex >= _activeWindowSize)
            {
                Evaluate(nowMs);
            }
        }

        private static void PushLiveTelemetrySample(double intervalMs)
        {
            if (intervalMs <= 0.1)
            {
                return;
            }

            _liveRing[_liveRingWriteIdx] = intervalMs;
            _liveRingWriteIdx = (_liveRingWriteIdx + 1) % LiveWindowSize;
            if (_liveRingCount < LiveWindowSize)
            {
                _liveRingCount++;
            }

            _liveSamplesSinceUpdate++;
            if (_liveSamplesSinceUpdate >= 10 && _liveRingCount >= 8)
            {
                _liveSamplesSinceUpdate = 0;
                int count = _liveRingCount;
                Span<double> sorted = stackalloc double[count];
                for (int i = 0; i < count; i++)
                {
                    sorted[i] = _liveRing[i];
                }
                sorted.Sort();

                float p50 = (float)sorted[count / 2];
                float p95 = (float)sorted[Math.Min(count - 1, (count * 95) / 100)];
                double p99 = sorted[Math.Min(count - 1, (count * 99) / 100)];
                float onePercentLow = p99 > 0.1 ? (float)Math.Clamp(1000.0 / p99, 0.0, 120.0) : 0f;

                Volatile.Write(ref _liveP50Bits, BitConverter.SingleToInt32Bits(p50));
                Volatile.Write(ref _liveP95Bits, BitConverter.SingleToInt32Bits(p95));
                Volatile.Write(ref _liveOnePercentLowFpsBits, BitConverter.SingleToInt32Bits(onePercentLow));
            }
        }

        private static void PushInterval(long intervalTicks)
        {
            if (_windowIndex >= _activeWindowSize)
            {
                return;
            }

            double intervalMs = intervalTicks / (double)Stopwatch.Frequency * 1000.0;
            _intervals[_windowIndex++] = Math.Min(intervalMs, MaxSampleMs);
        }

        private static void Evaluate(long nowMs)
        {
            int count = _activeWindowSize;
            _windowIndex = 0;
            _windowCount++;

            Span<double> sorted = stackalloc double[count];
            for (int i = 0; i < count; i++)
            {
                sorted[i] = _intervals[i];
            }

            sorted.Sort();

            double p95 = sorted[(count * 95) / 100];
            double median = sorted[count / 2];
            double busyFraction = _wallTicks > 0 ? _busyTicks / (double)_wallTicks : 0.0;

            _busyTicks = 0;
            _wallTicks = 0;

            double budgetMs = 1000.0 / MelioraFramePacing.TargetHz * MedianTolerance;

            bool slow = median > budgetMs;
            bool gpuBound = busyFraction >= GpuBusyForDownStep;
            bool periodicLog = _windowCount % LogEveryWindows == 0;

            if (slow && gpuBound)
            {
                _failStreak++;
                _passStreak = 0;
            }
            else
            {
                _failStreak = 0;

                if (slow)
                {
                    if (busyFraction < GpuIdleForCpuBoundLog && nowMs - _lastCpuBoundLogMs >= 10000)
                    {
                        _lastCpuBoundLogMs = nowMs;
                        Console.WriteLine($"[Meliora] adaptive: slow frames but GPU idle (gpuBusy={(int)(busyFraction * 100)}%), not touching scale (CPU-bound?)");
                    }
                }
                else if (busyFraction < GpuBusyForUpStep)
                {
                    _passStreak++;
                }
            }

            float floorScale = GetFloorScale(_startScale);
            bool stepped = false;

            if (slow &&
                gpuBound &&
                _failStreak >= _failWindowsToStepDown &&
                nowMs - _lastStepMs >= _downCooldownMs)
            {
                if (_scale > floorScale + 0.01f)
                {
                    float next = Math.Max(floorScale, _scale * _downStep);

                    if (next - floorScale < 0.01f)
                    {
                        next = floorScale;
                    }

                    Console.WriteLine($"[Meliora] adaptive: step down median={median:0.0}ms budget={budgetMs:0.0}ms gpuBusy={(int)(busyFraction * 100)}% scale={_scale:0.000}x -> {next:0.000}x");

                    _scale = next;
                    GraphicsConfig.ResScale = _scale;
                    _lastStepMs = nowMs;
                    _failStreak = 0;
                    _passStreak = 0;
                    stepped = true;
                }
                else if (periodicLog)
                {
                    Console.WriteLine($"[Meliora] adaptive: at floor ({floorScale:0.00}x) median={median:0.0}ms budget={budgetMs:0.0}ms gpuBusy={(int)(busyFraction * 100)}%");
                }
            }
            else if (!slow &&
                busyFraction < GpuBusyForUpStep &&
                _passStreak >= PassWindowsToStepUp &&
                nowMs - _lastStepMs >= UpCooldownMs &&
                _scale < _startScale - 0.001f)
            {
                long available = MemoryGovernor.AvailableBytes;

                if (available >= 0 && available < UpStepMinAvailableBytes)
                {
                    if (periodicLog)
                    {
                        Console.WriteLine($"[Meliora] adaptive: step up blocked, available={available / (1024 * 1024)}MB < {UpStepMinAvailableBytes / (1024 * 1024)}MB, scale={_scale:0.00}x");
                    }
                }
                else
                {
                    float next = _scale * UpStep;

                    if (next > _startScale - 0.01f)
                    {
                        next = _startScale;
                    }

                    Console.WriteLine($"[Meliora] adaptive: step up median={median:0.0}ms budget={budgetMs:0.0}ms gpuBusy={(int)(busyFraction * 100)}% scale={_scale:0.000}x -> {next:0.000}x");

                    _scale = next;
                    GraphicsConfig.ResScale = _scale;
                    _lastStepMs = nowMs;
                    _passStreak = 0;
                    stepped = true;
                }
            }

            if (periodicLog && !stepped)
            {
                Console.WriteLine($"[Meliora] adaptive: p95={p95:0.0}ms median={median:0.0}ms budget={budgetMs:0.0}ms gpuBusy={(int)(busyFraction * 100)}% scale={_scale:0.00}x");
            }
        }
    }
}
