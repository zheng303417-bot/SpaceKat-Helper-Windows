using System;

namespace SpaceKatMonitor
{
    internal static class NavigationCoreTests
    {
        private const double Tick = .008; // 125 Hz HID reports
        private static int _count;

        internal static string Run()
        {
            _count = 0;
            FullScaleKeepsAdapterContract();
            VectorDeadZoneKeepsDirection();
            CurveShapesStrength();
            ReleaseStopsAtOnce();
            SmoothingRemovesJitterButFollowsSteps();
            CrossTalkSuppression();
            CenterTracking();
            GapsAndInvalidClock();
            CalibrationAndSettings();
            CalibrationRequiresContinuousValidReports();
            AxisLayoutAndHorizonLock();
            return "PASS: " + _count + " navigation core checks (calibration, dead zone, curve, smoothing, cross-talk, release, 3DxWare layout, horizon lock)\r\n";
        }

        private static void AxisLayoutAndHorizonLock()
        {
            var output = new float[6];
            var layout = new NavigationFeel { Smoothing = 0, CrossTalk = 0, Curve = 0, ThreeDxLayout = true };
            // Device axes follow the SpaceMouse HID convention: Y toward the user, Z down.
            new NavigationCore().Process(Raw(0, 0, -512, 0, 0, 0), 1, 16, 0, 2, 1.5, layout, output);
            Require(Near(output[1], 2) && output[2] == 0, "3DxWare 布局：上提为上移，不缩放");
            new NavigationCore().Process(Raw(0, 512, 0, 0, 0, 0), 1, 16, 0, 2, 1.5, layout, output);
            Require(Near(output[2], 2) && output[1] == 0, "3DxWare 布局：往自己拉为放大");
            new NavigationCore().Process(Raw(512, 0, 0, 0, 0, 0), 1, 16, 0, 2, 1.5, layout, output);
            Require(Near(output[0], 2), "3DxWare 布局：右推为右移");
            new NavigationCore().Process(Raw(0, 0, 0, -512, 0, 0), 1, 16, 0, 2, 1.5, layout, output);
            Require(Near(output[3], 1.5), "3DxWare 布局：前倾为绕屏幕横轴前翻");
            new NavigationCore().Process(Raw(0, 0, 0, 0, 0, 512), 1, 16, 0, 2, 1.5, layout, output);
            Require(Near(output[4], 1.5) && output[5] == 0, "3DxWare 布局：拧帽为绕屏幕竖轴左右转");
            new NavigationCore().Process(Raw(0, 0, 0, 0, -512, 0), 1, 16, 0, 2, 1.5, layout, output);
            Require(Near(output[5], 1.5) && output[4] == 0, "3DxWare 布局：右侧下压为侧滚");
            new NavigationCore().Process(Raw(0, 512, 0, 0, 0, 0), 1, 16, 1 << 2, 2, 1.5, layout, output);
            Require(Near(output[2], -2), "反转按导航轴生效（Z 为缩放）");

            var locked = new NavigationFeel { Smoothing = 0, CrossTalk = 0, Curve = 0, ThreeDxLayout = true, LockHorizon = true };
            new NavigationCore().Process(Raw(0, 0, 0, 0, -512, 0), 1, 16, 0, 2, 1.5, locked, output);
            Require(AllZero(output), "锁定地平线时侧滚无输出");
            new NavigationCore().Process(Raw(0, 0, 0, 0, -150, 512), 1, 16, 0, 2, 1.5, locked, output);
            Require(Near(output[4], 1.5) && output[5] == 0, "锁定地平线时无意的侧倾不削弱左右转");

            NavigationFeel feel;
            Require(NavigationFeel.TryParse("60,30,20", out feel) && !feel.ThreeDxLayout && !feel.LockHorizon &&
                feel.Serialize() == "60,30,20", "旧手感文件保留原布局和全部调节参数");
            Require(NavigationFeel.TryParse(new NavigationFeel { ThreeDxLayout = false, LockHorizon = true }.Serialize(), out feel) &&
                !feel.ThreeDxLayout && feel.LockHorizon, "布局和地平线设置往返");
            Require(NavigationFeel.TryParse("50,40,50,1,0", out feel) && feel.ThreeDxLayout && !feel.LockHorizon,
                "可单独开启 3DxWare 布局");
            Require(!NavigationFeel.TryParse("50,40,50,2,0", out feel) && !NavigationFeel.TryParse("50,40,50,1", out feel),
                "拒绝无效的布局设置");
            var defaults = new NavigationFeel();
            Require(!defaults.ThreeDxLayout && !defaults.LockHorizon, "新功能默认关闭");

            // The layout is a proper rotation of the device frame, so diagonal pushes keep their direction.
            var device = new double[] { .1, .2, .3, .4, .5, .6 };
            var mapped = new double[6];
            NavigationCore.MapAxes(device, true, mapped);
            Require(Near(mapped[0] * mapped[0] + mapped[1] * mapped[1] + mapped[2] * mapped[2], .14) &&
                Near(mapped[3] * mapped[3] + mapped[4] * mapped[4] + mapped[5] * mapped[5], .77), "布局保持推力大小");
        }

        private static void FullScaleKeepsAdapterContract()
        {
            var core = new NavigationCore();
            var output = new float[6];
            var feel = new NavigationFeel();
            // Each channel is pushed alone, so cross-talk suppression must not affect a full push.
            core.Process(Raw(512, 0, 0, 0, 0, 0), 1, 16, 0, 2, 1.5, feel, output);
            Require(Near(output[0], 2) && output[1] == 0 && output[2] == 0, "满幅平移等于平移增益");
            core.Process(Raw(0, 0, -512, 0, 0, 0), 2, 16, 0, 2, 1.5, feel, output);
            Require(Near(output[2], -2), "满幅缩放等于平移增益");
            core.Process(Raw(0, 0, 0, 0, Int16.MinValue, 0), 3, 16, 1 << 4, 2, 1.5, feel, output);
            Require(Near(output[4], 1.5), "超量程限幅并按掩码反转");
            core.Process(Raw(0, 0, 0, 0, 0, 512), 4, 16, 0, .01, .01, feel, output);
            Require(Near(output[5], .01), "0.01× 最低倍率保留旋转输入");

            for (int axis = 0; axis < 6; axis++)
            {
                for (int direction = -1; direction <= 1; direction += 2)
                {
                    core.Reset();
                    var input = new short[6];
                    core.Process(input, 0, 16, 0, 2, 1.5, feel, output);
                    input[axis] = (short)(512 * direction);
                    for (int i = 1; i <= 250; i++)
                        core.Process(input, i * Tick, 16, 0, 2, 1.5, feel, output);
                    Require(Near(output[axis], direction * (axis < 3 ? 2 : 1.5)), "持续满幅最终达到设定增益");
                }
            }
        }

        private static void VectorDeadZoneKeepsDirection()
        {
            var core = new NavigationCore();
            var output = new float[6];
            var feel = new NavigationFeel { Smoothing = 0, CrossTalk = 0 };
            core.Process(Raw(15, 0, 0, 0, 0, 0), 1, 16, 0, 1, 1, feel, output);
            Require(output[0] == 0, "死区内无输出");
            // Each axis alone is inside the dead zone, but the push is not.
            core.Process(Raw(13, 13, 0, 0, 0, 0), 2, 16, 0, 1, 1, feel, output);
            Require(output[0] > 0 && output[0] == output[1], "斜推按向量越过死区并保持 45°");
            core.Process(Raw(300, 150, 0, 0, 0, 0), 3, 16, 0, 1, 1, feel, output);
            Require(Math.Abs(output[0] / output[1] - 2) < 1e-4, "斜推方向保持 2:1");
            core.Process(Raw(512, 512, 0, 0, 0, 0), 4, 16, 0, 1, 1, feel, output);
            Require(Near(Math.Sqrt(output[0] * output[0] + output[1] * output[1]), 1), "斜推到角落时速度不超过满幅");
        }

        private static void CurveShapesStrength()
        {
            var output = new float[6];
            var linear = new NavigationFeel { Curve = 0, Smoothing = 0, CrossTalk = 0 };
            var cubic = new NavigationFeel { Curve = 1, Smoothing = 0, CrossTalk = 0 };
            new NavigationCore().Process(Raw(256, 0, 0, 0, 0, 0), 1, 0, 0, 1, 1, linear, output);
            Require(Near(output[0], .5), "曲线 0 为线性");
            new NavigationCore().Process(Raw(256, 0, 0, 0, 0, 0), 1, 0, 0, 1, 1, cubic, output);
            Require(Near(output[0], .125), "曲线 1 为三次方");
            float previous = 0;
            var core = new NavigationCore();
            var feel = new NavigationFeel { Smoothing = 0, CrossTalk = 0 };
            for (int value = 20; value <= 512; value += 4)
            {
                core.Process(Raw(0, 0, 0, value, 0, 0), value, 16, 0, 1, 1, feel, output);
                Require(output[3] > previous, "力度增加时速度单调增加");
                previous = output[3];
            }
            Require(Near(previous, 1), "曲线终点为满速");
        }

        private static void ReleaseStopsAtOnce()
        {
            var core = new NavigationCore();
            var output = new float[6];
            var feel = new NavigationFeel { Smoothing = 1 };
            double time = 1;
            for (int i = 0; i < 25; i++, time += Tick) core.Process(Raw(0, 0, 0, 400, 0, 0), time, 16, 0, 1, 1, feel, output);
            Require(output[3] > .3, "持续推动有输出");
            core.Process(Raw(0, 0, 0, 10, 0, 0), time, 16, 0, 1, 1, feel, output);
            Require(output[3] == 0, "回到死区内立即停止，不拖尾");
            core.Process(Raw(0, 0, 0, 0, 0, 0), time + Tick, 16, 0, 1, 1, feel, output);
            Require(AllZero(output), "松手后保持静止");
        }

        private static void SmoothingRemovesJitterButFollowsSteps()
        {
            var feel = new NavigationFeel { Curve = 0, CrossTalk = 0 };
            var raw = new NavigationFeel { Curve = 0, CrossTalk = 0, Smoothing = 0 };
            double filteredSpread = JitterSpread(feel), rawSpread = JitterSpread(raw);
            Require(rawSpread > 0 && filteredSpread < rawSpread * .3, "平滑把 ±12 计数的抖动压到三成以下");

            // A sudden push reaches 90 % within 100 ms at the default smoothing.
            var core = new NavigationCore();
            var output = new float[6];
            double time = 1;
            core.Process(Raw(0, 0, 0, 0, 0, 0), time, 0, 0, 1, 1, feel, output);
            float target = 400 / 512f;
            double reached = -1;
            for (int i = 1; i <= 40; i++)
            {
                time += Tick;
                core.Process(Raw(400, 0, 0, 0, 0, 0), time, 0, 0, 1, 1, feel, output);
                if (output[0] >= .9 * target) { reached = i * Tick; break; }
            }
            Require(reached > 0 && reached <= .1, "阶跃输入 100 ms 内达到 90 %");
        }

        private static double JitterSpread(NavigationFeel feel)
        {
            var core = new NavigationCore();
            var output = new float[6];
            double time = 1, min = Double.MaxValue, max = Double.MinValue;
            for (int i = 0; i < 200; i++, time += Tick)
            {
                core.Process(Raw((short)(200 + (i % 2 == 0 ? 12 : -12)), 0, 0, 0, 0, 0), time, 0, 0, 1, 1, feel, output);
                if (i < 100) continue;
                min = Math.Min(min, output[0]);
                max = Math.Max(max, output[0]);
            }
            return max - min;
        }

        private static void CrossTalkSuppression()
        {
            var output = new float[6];
            var on = new NavigationFeel { Smoothing = 0, Curve = 0, CrossTalk = .5 };
            var off = new NavigationFeel { Smoothing = 0, Curve = 0, CrossTalk = 0 };
            new NavigationCore().Process(Raw(450, 0, 0, 50, 0, 0), 1, 16, 0, 1, 1, on, output);
            Require(output[0] > .8 && output[3] == 0, "平移时压掉一成左右的误旋转");
            new NavigationCore().Process(Raw(450, 0, 0, 50, 0, 0), 1, 16, 0, 1, 1, off, output);
            Require(output[3] > 0, "关闭防串扰时保留小分量");
            new NavigationCore().Process(Raw(400, 0, 0, 350, 0, 0), 1, 16, 0, 1, 1, on, output);
            Require(output[0] > .7 && output[3] > .6, "有意的平移加旋转都保留");
            new NavigationCore().Process(Raw(0, 0, 0, 450, 0, 0), 1, 16, 0, 1, 1, on, output);
            Require(output[3] > .8, "单独旋转不受影响");
        }

        private static void CenterTracking()
        {
            var core = new NavigationCore();
            var output = new float[6];
            var feel = new NavigationFeel();
            double time = 1;
            for (int i = 0; i < 1500; i++, time += Tick) core.Process(Raw(6, 0, 0, 0, -5, 0), time, 16, 0, 1, 1, feel, output);
            Require(Math.Abs(core.Drift(0) - 6) < .1 && Math.Abs(core.Drift(4) + 5) < .1 && AllZero(output), "静止时跟踪零点漂移");
            for (int i = 0; i < 50; i++, time += Tick) core.Process(Raw(300, 0, 0, 0, 0, 0), time, 16, 0, 1, 1, feel, output);
            Require(Math.Abs(core.Drift(0) - 6) < .1, "推动时不跟踪零点");
            core.Reset();
            for (int i = 0; i < 1500; i++, time += Tick) core.Process(Raw(0, 0, 0, 0, 0, 30), time, 16, 0, 1, 1, feel, output);
            Require(core.Drift(5) == 0, "超出跟踪范围的偏移不被当成漂移");
            for (int i = 0; i < 1500; i++, time += Tick) core.Process(Raw(5, 0, 0, 0, 0, 0), time, 0, 0, 1, 1, feel, output);
            Require(core.Drift(0) == 0 && output[0] > 0, "零死区下的小幅持续输入保持输出");
            core.Reset();
            for (int i = 0; i < 1500; i++, time += Tick) core.Process(Raw(0, 0, 0, 75, 75, 75), time, 128, 0, 1, 1, feel, output);
            Require(core.Drift(3) == 0 && output[3] > 0, "合力越过死区时不学习零点漂移");
        }

        private static void GapsAndInvalidClock()
        {
            var core = new NavigationCore();
            var output = new float[6];
            var feel = new NavigationFeel { Smoothing = 1, Curve = 0, CrossTalk = 0 };
            core.Process(Raw(0, 0, 0, 0, 0, 0), 1, 0, 0, 1, 1, feel, output);
            core.Process(Raw(512, 0, 0, 0, 0, 0), 1.5, 0, 0, 1, 1, feel, output);
            Require(Near(output[0], 1), "长时间无数据后不沿用旧滤波状态");
            float before = output[0];
            core.Process(Raw(512, 0, 0, 0, 0, 0), 1.5, 0, 0, 1, 1, feel, output);
            Require(output[0] == before, "重复报告不推进滤波");
            core.Process(Raw(0, 0, 0, 0, 0, 0), 1.5, 0, 0, 1, 1, feel, output);
            Require(AllZero(output), "同一时刻收到回中报告也立即停止");
            core.Process(Raw(512, 0, 0, 0, 0, 0), 2, 0, 0, 1, 1, feel, output);
            core.Process(Raw(512, 0, 0, 0, 0, 0), 1, 0, 0, 1, 1, feel, output);
            Require(AllZero(output), "时钟倒退丢弃旧运动");
            core.Process(Raw(512, 0, 0, 0, 0, 0), 1 + Tick, 0, 0, 1, 1, feel, output);
            Require(Near(output[0], 1), "下一份有效报告无需等旧时间即可恢复");
            core.Process(Raw(512, 0, 0, 0, 0, 0), Double.NaN, 0, 0, 1, 1, feel, output);
            Require(AllZero(output), "无效时钟归零");
        }

        private static void CalibrationRequiresContinuousValidReports()
        {
            var recorder = new CalibrationRecorder();
            short[] neutral = Raw(24, 0, 0, 0, 0, 0);
            recorder.Observe(neutral, 0);
            recorder.Observe(neutral, 1.6);
            Require(recorder.Stage == CalibrationStage.Rest, "间隔过长的两帧不足以记录零点");
            for (int i = 1; i <= 100; i++) recorder.Observe(neutral, 1.6 + i * Tick);
            recorder.Observe(neutral, 1);
            for (int i = 1; i <= 100; i++) recorder.Observe(neutral, 1 + i * Tick);
            Require(recorder.Stage == CalibrationStage.Rest, "时钟倒退重新计算连续静置时间");

            recorder = new CalibrationRecorder();
            short[] invalid = Raw(3000, 0, 0, 0, 0, 0);
            for (int i = 0; i <= 200; i++) recorder.Observe(invalid, i * Tick);
            string missing;
            Require(recorder.Finish(out missing) == null, "超出设置可保存范围的中心不生效");
            short[] limit = Raw(2048, 0, 0, 0, 0, 0);
            for (int i = 201; i <= 410; i++) recorder.Observe(limit, i * Tick);
            AxisCalibration result = recorder.Finish(out missing);
            AxisCalibration parsed;
            Require(result != null && AxisCalibration.TryParse(result.Serialize(), out parsed) && parsed.Center[0] == 2048,
                "校准允许的边界值可以重新载入");
        }

        private static void CalibrationAndSettings()
        {
            var recorder = new CalibrationRecorder();
            double time = 0;
            // Moving during the rest step restarts it.
            recorder.Observe(Raw(20, 0, 0, 0, 0, 0), time);
            recorder.Observe(Raw(200, 0, 0, 0, 0, 0), time += Tick);
            Require(recorder.Stage == CalibrationStage.Rest, "静置阶段有动作时重新计时");
            bool changed = false;
            for (int i = 0; i < 200 && !changed; i++)
                changed = recorder.Observe(Raw((short)(i % 2 == 0 ? 18 : 22), -4, 0, 0, 0, 0), time += Tick);
            Require(changed && recorder.Stage == CalibrationStage.Sweep && recorder.Covered == 0, "静置 1.5 秒后记录中心");
            recorder.Observe(Raw(400, 0, 0, 0, 0, 0), time += Tick);
            recorder.Observe(Raw(-380, 0, 0, 0, 0, 0), time += Tick);
            recorder.Observe(Raw(0, 300, 0, 0, 0, 0), time += Tick);
            Require(recorder.Covered == 3, "统计已推到底的方向");
            string missing;
            AxisCalibration calibration = recorder.Finish(out missing);
            Require(calibration != null && Math.Abs(calibration.Center[0] - 20) < .5 && Math.Abs(calibration.Positive[0] - 380) < .5 &&
                Math.Abs(calibration.Negative[0] - 400) < .5, "按中心计算两个方向的量程");
            Require(Math.Abs(calibration.Negative[1] - 304) < .5 && calibration.Positive[2] == 512 &&
                missing != null && missing.Contains("Y−") && missing.Contains("Rz+") && !missing.Contains("X"),
                "未覆盖方向借用反方向或默认量程并列出");

            var core = new NavigationCore { Calibration = calibration };
            var output = new float[6];
            core.Process(Raw(400, -4, 0, 0, 0, 0), 1, 16, 0, 1, 1, new NavigationFeel(), output);
            Require(Near(output[0], 1), "校准后实际满幅即满速");

            AxisCalibration parsed;
            Require(AxisCalibration.TryParse(calibration.Serialize(), out parsed) && parsed.Positive[0] == calibration.Positive[0] &&
                parsed.Center[1] == calibration.Center[1], "校准文件往返");
            Require(!AxisCalibration.TryParse("1,2,3", out parsed) && !AxisCalibration.TryParse(
                "0,10,512,0,512,512,0,512,512,0,512,512,0,512,512,0,512,512", out parsed), "拒绝损坏或量程过小的校准文件");
            NavigationFeel feel;
            Require(NavigationFeel.TryParse(new NavigationFeel { Curve = .7, Smoothing = .2, CrossTalk = 0 }.Serialize(), out feel) &&
                Near(feel.Curve, .7) && Near(feel.Smoothing, .2) && feel.CrossTalk == 0, "手感设置往返");
            Require(!NavigationFeel.TryParse("50,50", out feel) && !NavigationFeel.TryParse("50,101,0", out feel), "拒绝无效手感设置");
        }

        private static short[] Raw(int x, int y, int z, int rx, int ry, int rz)
        {
            return new[] { (short)x, (short)y, (short)z, (short)rx, (short)ry, (short)rz };
        }

        private static bool Near(double actual, double expected) { return Math.Abs(actual - expected) < 1e-4; }

        private static bool AllZero(float[] values)
        {
            foreach (float value in values) if (value != 0) return false;
            return true;
        }

        private static void Require(bool passed, string description)
        {
            _count++;
            if (!passed) throw new InvalidOperationException("运动核心自测失败（第 " + _count + " 项）：" + description);
        }
    }
}
