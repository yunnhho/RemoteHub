using System;
using RemoteHub.Protocol;

namespace RemoteHub.Agent.Helper
{
    /// <summary>
    /// Quality/fps policy. HIGH = q85, LOW = q40 + 10 fps cap, AUTO = AIMD on send time:
    /// a slow send (more than half the frame interval) lowers quality, then fps; 10 fast sends in a row raise fps, then quality.
    /// </summary>
    public sealed class RateController
    {
        public const int HighQuality = 85, LowQuality = 40, LowFpsCap = 10;
        public const int AutoMinQuality = 30, AutoMaxQuality = 75, AutoStartQuality = 65, MinFps = 5;
        private const int CalmFramesToRecover = 10;

        private StreamQuality _mode = StreamQuality.Auto;
        private int _maxFps;
        private int _defaultFps = 15;
        private int _autoQuality = AutoStartQuality;
        private int _autoFps = int.MaxValue;
        private int _calm;

        public int Quality
        {
            get
            {
                if (_mode == StreamQuality.High) return HighQuality;
                if (_mode == StreamQuality.Low) return LowQuality;
                return _autoQuality;
            }
        }

        public int Fps { get { return _mode == StreamQuality.Auto ? Math.Min(_autoFps, FpsCap) : FpsCap; } }

        public int IntervalMs { get { return 1000 / Fps; } }

        private int FpsCap
        {
            get
            {
                int cap = _defaultFps;
                if (_maxFps > 0) cap = Math.Min(cap, _maxFps);
                if (_mode == StreamQuality.Low) cap = Math.Min(cap, LowFpsCap);
                return Math.Max(1, cap);
            }
        }

        /// <summary>Returns true when the quality mode changed (caller sends a key frame at the new quality).</summary>
        public bool Configure(StreamQuality mode, int maxFps)
        {
            bool changed = mode != _mode;
            _mode = mode;
            _maxFps = Math.Max(0, maxFps);
            return changed;
        }

        /// <summary>Capturer capability: 30 fps for DXGI, 15 fps for GDI.</summary>
        public void SetDefaultFps(int fps) { _defaultFps = Math.Max(1, fps); }

        public void OnFrameSent(long sendMs)
        {
            if (_mode != StreamQuality.Auto) return;
            int interval = IntervalMs;
            if (sendMs > interval / 2)
            {
                _calm = 0;
                if (_autoQuality > AutoMinQuality) _autoQuality = Math.Max(AutoMinQuality, _autoQuality - 10);
                else _autoFps = Math.Max(MinFps, Fps * 3 / 4);
            }
            else if (sendMs < interval / 5 && ++_calm >= CalmFramesToRecover)
            {
                _calm = 0;
                if (Fps < FpsCap) _autoFps = Math.Min(FpsCap, Fps + Math.Max(1, Fps / 4));
                else _autoQuality = Math.Min(AutoMaxQuality, _autoQuality + 5);
            }
        }
    }
}
