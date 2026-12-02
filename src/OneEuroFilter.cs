using System;

namespace SpaceKatMonitor
{
    /// <summary>Adaptive low-pass filter for a normalized input axis.</summary>
    internal sealed class OneEuroFilter
    {
        internal const int DefaultSmoothing = 40;
        private const double Beta = 2.0;
        private const double DerivativeCutoff = 1.0;
        private double _value, _slope;
        private bool _ready;

        internal static double MinimumCutoff(double smoothing) { return 12 * Math.Pow(.1, smoothing); }

        internal void Clear() { _ready = false; _value = _slope = 0; }

        internal void Reset(double value)
        {
            _value = value;
            _slope = 0;
            _ready = true;
        }

        internal double Filter(double value, double dt, double minCutoff)
        {
            if (!_ready)
            {
                Reset(value);
                return value;
            }
            if (dt == 0) return _value;
            double slope = (value - _value) / dt;
            _slope += Alpha(dt, DerivativeCutoff) * (slope - _slope);
            _value += Alpha(dt, minCutoff + Beta * Math.Abs(_slope)) * (value - _value);
            return _value;
        }

        private static double Alpha(double dt, double cutoff)
        {
            double tau = 1 / (2 * Math.PI * cutoff);
            return 1 / (1 + tau / dt);
        }
    }
}
