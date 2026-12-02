using System;
using System.Globalization;

namespace SpaceKatMonitor
{
    /// <summary>
    /// Shared six-axis motion shaping for every 3D navigation target.
    ///
    /// Pipeline per call: calibration → slow center tracking → adaptive smoothing
    /// (One-Euro) → per-channel vector dead zone → cross-talk suppression →
    /// response curve → gain. Channels are pan (X, Y), zoom (Z) and rotation
    /// (Rx, Ry, Rz). The output keeps the existing adapter contract: a full
    /// single-axis push yields exactly the configured gain, so adapters need
    /// no change at steady state.
    ///
    /// Call Process once per new HID report with its monotonic timestamp.
    /// Output ticks publish the result without advancing the filters.
    /// </summary>
    internal sealed class NavigationCore
    {
        internal const double FullScale = 512;
        internal const double MaxGapSeconds = .25;
        internal const double CenterTrackSeconds = 2.0;
        internal const double MaxCenterDrift = .08;
        private static readonly int[][] Channels = { new[] { 0, 1 }, new[] { 2 }, new[] { 3, 4, 5 } };

        private readonly OneEuroFilter[] _filters =
        {
            new OneEuroFilter(), new OneEuroFilter(), new OneEuroFilter(),
            new OneEuroFilter(), new OneEuroFilter(), new OneEuroFilter()
        };
        private readonly double[] _drift = new double[6];
        private readonly double[] _device = new double[6];
        private readonly double[] _normalized = new double[6];
        private readonly double[] _filtered = new double[6];
        private readonly double[] _strength = new double[3];
        private readonly double[] _length = new double[3];
        private double _lastTime;
        private bool _started;
        private AxisCalibration _calibration = new AxisCalibration();

        internal AxisCalibration Calibration
        {
            get { return _calibration; }
            set
            {
                _calibration = value ?? new AxisCalibration();
                Reset();
            }
        }

        /// <summary>Center drift learned while the cap rests, in raw counts. Exposed for tests and diagnostics.</summary>
        internal double Drift(int axis) { return _drift[axis]; }

        internal void Reset()
        {
            _started = false;
            _lastTime = 0;
            Array.Clear(_drift, 0, 6);
            foreach (OneEuroFilter filter in _filters) filter.Clear();
        }

        internal void Process(short[] raw, double time, int deadZoneCounts, int invertMask,
            double linear, double angular, NavigationFeel feel, float[] output)
        {
            if (raw == null || raw.Length < 6 || output == null || output.Length < 6) throw new ArgumentException("需要六轴数据。");
            if (feel == null) feel = new NavigationFeel();
            if (Double.IsNaN(time) || Double.IsInfinity(time) || time < 0 || (_started && time < _lastTime))
            {
                Reset();
                Array.Clear(output, 0, 6);
                return;
            }

            double dt = _started ? time - _lastTime : 0;
            bool continuous = _started && dt <= MaxGapSeconds;
            _started = true;
            _lastTime = time;

            double deadZone = Clamp(deadZoneCounts / FullScale, 0, .5);
            double band = Math.Min(deadZone, Math.Max(.6 * deadZone, .015));
            bool resting = deadZone > 0;
            for (int i = 0; i < 6; i++)
            {
                double offset = raw[i] - _calibration.Center[i] - _drift[i];
                double range = offset >= 0 ? _calibration.Positive[i] : _calibration.Negative[i];
                double value = Clamp(offset / range, -1, 1);
                _device[i] = value;
                if (Math.Abs(value) >= band) resting = false;
            }
            MapAxes(_device, feel.ThreeDxLayout, _normalized);
            for (int i = 0; i < 6; i++)
                if ((invertMask & (1 << i)) != 0) _normalized[i] = -_normalized[i];

            // Follow slow sensor drift only while every axis rests near center.
            if (resting && continuous && dt > 0 &&
                Length(_normalized, Channels[0]) <= deadZone &&
                Length(_normalized, Channels[2]) <= deadZone)
            {
                double follow = 1 - Math.Exp(-dt / CenterTrackSeconds);
                for (int i = 0; i < 6; i++)
                {
                    double limit = MaxCenterDrift * .5 * (_calibration.Positive[i] + _calibration.Negative[i]);
                    _drift[i] = Clamp(_drift[i] + (raw[i] - _calibration.Center[i] - _drift[i]) * follow, -limit, limit);
                }
            }

            // Horizon lock drops roll before smoothing, so an unintended twist of the
            // wrist neither tilts the horizon nor counts toward the rotation strength.
            if (feel.LockHorizon) _normalized[5] = 0;

            double smoothing = Clamp(feel.Smoothing, 0, 1);
            double minCutoff = OneEuroFilter.MinimumCutoff(smoothing);
            for (int c = 0; c < Channels.Length; c++)
            {
                int[] axes = Channels[c];
                double rawLength = Length(_normalized, axes);
                if (rawLength <= deadZone)
                {
                    // Release stops at once. The filter restarts from rest on the next push.
                    foreach (int i in axes)
                    {
                        _filters[i].Reset(_normalized[i]);
                        _filtered[i] = 0;
                    }
                    _strength[c] = _length[c] = 0;
                    continue;
                }
                foreach (int i in axes)
                {
                    if (!continuous || smoothing <= 0) _filters[i].Reset(_normalized[i]);
                    _filtered[i] = continuous && smoothing > 0
                        ? _filters[i].Filter(_normalized[i], dt, minCutoff)
                        : _normalized[i];
                }
                double length = Length(_filtered, axes);
                _length[c] = length;
                _strength[c] = Clamp((Math.Min(1, length) - deadZone) / (1 - deadZone), 0, 1);
            }

            double strongest = Math.Max(_strength[0], Math.Max(_strength[1], _strength[2]));
            double crossTalk = Clamp(feel.CrossTalk, 0, 1);
            double curve = Clamp(feel.Curve, 0, 1);
            for (int c = 0; c < Channels.Length; c++)
            {
                double strength = _strength[c];
                double weight = 1;
                if (crossTalk > 0 && strength > 0 && strength < strongest)
                    weight = SmoothStep(.25 * crossTalk, .6 * crossTalk, strength / strongest);
                double shaped = ((1 - curve) * strength + curve * strength * strength * strength) * weight;
                double gain = Clamp(c == 2 ? angular : linear, 0, 3);
                foreach (int i in Channels[c])
                    output[i] = shaped <= 0 || _length[c] <= 0 ? 0f : (float)(_filtered[i] / _length[c] * shaped * gain);
            }
        }

        /// <summary>
        /// Maps device axes to navigation axes. Device axes follow the SpaceMouse HID
        /// convention: X right, Y toward the user, Z down, rotations right-handed about
        /// those. Navigation axes: X/Y move the model right/up, Z zooms in, and Rx/Ry/Rz
        /// turn the camera about the screen's right, up and toward-viewer axes (the model
        /// appears to turn the opposite way).
        ///
        /// The 3DxWare layout is object mode: the model follows the cap. Push right moves
        /// it right, lift moves it up, pull toward you zooms in, tilting the cap forward
        /// tips the model's top away, twisting clockwise (seen from above) spins it
        /// clockwise, and pressing the right side down rolls it clockwise.
        /// The legacy layout passes device axes straight through (lift zooms).
        /// </summary>
        internal static void MapAxes(double[] device, bool threeDxLayout, double[] navigation)
        {
            if (!threeDxLayout)
            {
                Array.Copy(device, navigation, 6);
                return;
            }
            double x = device[0], y = device[1], z = device[2], rx = device[3], ry = device[4], rz = device[5];
            navigation[0] = x;
            navigation[1] = -z;
            navigation[2] = y;
            navigation[3] = -rx;
            navigation[4] = rz;
            navigation[5] = -ry;
        }

        private static double Length(double[] values, int[] axes)
        {
            double sum = 0;
            foreach (int i in axes) sum += values[i] * values[i];
            return Math.Sqrt(sum);
        }

        internal static double Clamp(double value, double min, double max)
        {
            return Double.IsNaN(value) || value < min ? min : value > max ? max : value;
        }

        private static double SmoothStep(double edge0, double edge1, double x)
        {
            double t = Clamp((x - edge0) / (edge1 - edge0), 0, 1);
            return t * t * (3 - 2 * t);
        }

    }

    /// <summary>
    /// Feel settings shared by all navigation targets. Curve, Smoothing and CrossTalk are 0–1.
    /// The axis layout and horizon lock are opt-in.
    /// </summary>
    internal sealed class NavigationFeel
    {
        internal const string FileName = "navigation-feel.txt";
        internal const double DefaultCurve = .5, DefaultSmoothing = OneEuroFilter.DefaultSmoothing / 100.0, DefaultCrossTalk = .5;
        internal double Curve = DefaultCurve, Smoothing = DefaultSmoothing, CrossTalk = DefaultCrossTalk;

        /// <summary>3DxWare object-mode axis layout: pull toward you zooms, lift pans up. See NavigationCore.MapAxes.</summary>
        internal bool ThreeDxLayout;

        /// <summary>No roll; adapters spin about the world's vertical axis so the horizon stays level.</summary>
        internal bool LockHorizon;

        internal string Serialize()
        {
            string feel = String.Format(CultureInfo.InvariantCulture, "{0},{1},{2}",
                Percent(Curve), Percent(Smoothing), Percent(CrossTalk));
            if (!ThreeDxLayout && !LockHorizon) return feel;
            return String.Format(CultureInfo.InvariantCulture, "{0},{1},{2}",
                feel, ThreeDxLayout ? 1 : 0, LockHorizon ? 1 : 0);
        }

        internal static bool TryParse(string text, out NavigationFeel feel)
        {
            feel = null;
            if (text == null) return false;
            string[] fields = text.Trim().Split(',');
            int curve, smoothing, crossTalk, layout = 0, lockHorizon = 0;
            if ((fields.Length != 3 && fields.Length != 5) || !TryPercent(fields[0], out curve) ||
                !TryPercent(fields[1], out smoothing) || !TryPercent(fields[2], out crossTalk)) return false;
            if (fields.Length == 5 && (!TryFlag(fields[3], out layout) || !TryFlag(fields[4], out lockHorizon))) return false;
            feel = new NavigationFeel
            {
                Curve = curve / 100.0, Smoothing = smoothing / 100.0, CrossTalk = crossTalk / 100.0,
                ThreeDxLayout = layout == 1, LockHorizon = lockHorizon == 1
            };
            return true;
        }

        private static bool TryFlag(string text, out int value)
        {
            return Int32.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
                (value == 0 || value == 1);
        }

        private static int Percent(double value) { return (int)Math.Round(NavigationCore.Clamp(value, 0, 1) * 100); }

        private static bool TryPercent(string text, out int value)
        {
            return Int32.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) &&
                value >= 0 && value <= 100;
        }
    }

    /// <summary>Per-axis rest center and travel in each direction, in raw HID counts.</summary>
    internal sealed class AxisCalibration
    {
        internal const string FileName = "navigation-calibration.txt";
        internal const double MinimumRange = 96;
        internal const double MaximumRange = 32767;
        internal const double MaximumCenter = 2048;
        internal readonly double[] Center = new double[6];
        internal readonly double[] Positive = { 512, 512, 512, 512, 512, 512 };
        internal readonly double[] Negative = { 512, 512, 512, 512, 512, 512 };

        internal bool IsDefault
        {
            get
            {
                for (int i = 0; i < 6; i++)
                    if (Center[i] != 0 || Positive[i] != 512 || Negative[i] != 512) return false;
                return true;
            }
        }

        internal string Serialize()
        {
            var parts = new string[18];
            for (int i = 0; i < 6; i++)
            {
                parts[i * 3] = Center[i].ToString("0.##", CultureInfo.InvariantCulture);
                parts[i * 3 + 1] = Positive[i].ToString("0.##", CultureInfo.InvariantCulture);
                parts[i * 3 + 2] = Negative[i].ToString("0.##", CultureInfo.InvariantCulture);
            }
            return String.Join(",", parts);
        }

        internal static bool TryParse(string text, out AxisCalibration calibration)
        {
            calibration = null;
            if (text == null) return false;
            string[] fields = text.Trim().Split(',');
            if (fields.Length != 18) return false;
            var result = new AxisCalibration();
            for (int i = 0; i < 6; i++)
            {
                double center, positive, negative;
                if (!TryNumber(fields[i * 3], out center) || !TryNumber(fields[i * 3 + 1], out positive) ||
                    !TryNumber(fields[i * 3 + 2], out negative) || Math.Abs(center) > MaximumCenter ||
                    !ValidRange(positive) || !ValidRange(negative)) return false;
                result.Center[i] = center;
                result.Positive[i] = positive;
                result.Negative[i] = negative;
            }
            calibration = result;
            return true;
        }

        internal static bool ValidRange(double range) { return range >= MinimumRange && range <= MaximumRange; }

        private static bool TryNumber(string text, out double value)
        {
            return Double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                !Double.IsNaN(value) && !Double.IsInfinity(value);
        }
    }

    internal enum CalibrationStage { Rest, Sweep }

    /// <summary>
    /// Two-step calibration. Rest: the cap is left alone until it stays still for
    /// RestSeconds, giving the center. Sweep: each axis is pushed or twisted to its
    /// end in both directions, giving the travel.
    /// </summary>
    internal sealed class CalibrationRecorder
    {
        internal const double RestSeconds = 1.5;
        internal const double RestSpread = 40;
        private readonly double[] _sum = new double[6];
        private readonly double[] _min = new double[6];
        private readonly double[] _max = new double[6];
        private readonly double[] _center = new double[6];
        private int _samples;
        private double _restStart = Double.NaN;
        private double _lastTime = Double.NaN;

        internal CalibrationStage Stage { get; private set; }

        internal int Covered
        {
            get
            {
                int count = 0;
                for (int i = 0; i < 6; i++)
                {
                    if (Stage == CalibrationStage.Sweep && AxisCalibration.ValidRange(Math.Round(_max[i] - _center[i], 2))) count++;
                    if (Stage == CalibrationStage.Sweep && AxisCalibration.ValidRange(Math.Round(_center[i] - _min[i], 2))) count++;
                }
                return count;
            }
        }

        /// <summary>Returns true when the stage or the covered direction count changed.</summary>
        internal bool Observe(short[] raw, double time)
        {
            if (raw == null || raw.Length < 6 || Double.IsNaN(time) || Double.IsInfinity(time) ||
                time < 0 || time == _lastTime || (Stage == CalibrationStage.Sweep && time < _lastTime)) return false;
            double gap = time - _lastTime;
            _lastTime = time;
            if (Stage == CalibrationStage.Rest)
            {
                bool restart = Double.IsNaN(_restStart) || gap < 0 || gap > NavigationCore.MaxGapSeconds;
                for (int i = 0; i < 6; i++)
                {
                    if (Math.Abs((int)raw[i]) > AxisCalibration.MaximumCenter)
                    {
                        _restStart = Double.NaN;
                        return false;
                    }
                    if (!restart && Math.Max(_max[i], raw[i]) - Math.Min(_min[i], raw[i]) > RestSpread) restart = true;
                }
                if (restart)
                {
                    _restStart = time;
                    _samples = 0;
                    for (int i = 0; i < 6; i++)
                    {
                        _sum[i] = 0;
                        _min[i] = _max[i] = raw[i];
                    }
                }
                _samples++;
                for (int i = 0; i < 6; i++)
                {
                    _sum[i] += raw[i];
                    _min[i] = Math.Min(_min[i], raw[i]);
                    _max[i] = Math.Max(_max[i], raw[i]);
                }
                if (time - _restStart < RestSeconds) return false;
                for (int i = 0; i < 6; i++) _center[i] = _min[i] = _max[i] = _sum[i] / _samples;
                Stage = CalibrationStage.Sweep;
                return true;
            }
            int before = Covered;
            for (int i = 0; i < 6; i++)
            {
                _min[i] = Math.Min(_min[i], raw[i]);
                _max[i] = Math.Max(_max[i], raw[i]);
            }
            return Covered != before;
        }

        /// <summary>
        /// Builds the calibration. A direction that was not reached borrows the
        /// opposite direction's travel, or keeps the default when neither was reached.
        /// Returns null while the center is still unknown.
        /// </summary>
        internal AxisCalibration Finish(out string missing)
        {
            missing = null;
            if (Stage != CalibrationStage.Sweep) return null;
            string[] names = { "X", "Y", "Z", "Rx", "Ry", "Rz" };
            var result = new AxisCalibration();
            var gaps = new System.Collections.Generic.List<string>();
            for (int i = 0; i < 6; i++)
            {
                double positive = Math.Round(_max[i] - _center[i], 2), negative = Math.Round(_center[i] - _min[i], 2);
                bool hasPositive = AxisCalibration.ValidRange(positive), hasNegative = AxisCalibration.ValidRange(negative);
                if (!hasPositive) gaps.Add(names[i] + "+");
                if (!hasNegative) gaps.Add(names[i] + "−");
                result.Center[i] = Math.Round(_center[i], 2);
                result.Positive[i] = hasPositive ? positive : hasNegative ? negative : result.Positive[i];
                result.Negative[i] = hasNegative ? negative : hasPositive ? positive : result.Negative[i];
            }
            if (gaps.Count > 0) missing = String.Join("、", gaps.ToArray());
            return result;
        }
    }
}
