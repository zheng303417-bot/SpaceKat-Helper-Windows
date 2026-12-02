using System;
using System.IO;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.Windows.Media.Media3D;

namespace SpaceKatMonitor
{
    internal static class NavigationBridgeTests
    {
        internal static string Run()
        {
            float[] axes = { 2, -2, 0, 1.5f, 1.5f, -1.5f };
            string name = @"Local\SpaceKat.Navigation.test." + Guid.NewGuid().ToString("N");
            using (var writer = new NavigationBridge(name))
            using (var map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read))
            using (var reader = map.CreateViewAccessor(0, NavigationBridge.Size, MemoryMappedFileAccess.Read))
            {
                long now = NavigationBridge.GetTickCount64();
                writer.Publish(NavigationTarget.Blender, now, axes);
                Require((reader.ReadInt32(0) & 1) == 0 && reader.ReadInt32(4) == NavigationBridge.Magic && reader.ReadInt32(8) == 1,
                    "本机只读映射、版本和目标");
                Require(reader.ReadInt64(24) > now && reader.ReadInt64(24) <= now + NavigationBridge.SampleTimeoutMs &&
                    reader.ReadSingle(32) == 2 && reader.ReadSingle(52) == -1.5f, "有效报告及到期时间");
                writer.Publish(NavigationTarget.FreeCAD, now - NavigationBridge.SampleTimeoutMs, axes);
                Require(reader.ReadInt32(8) == 3 && reader.ReadInt64(16) > now && reader.ReadInt64(24) == 0 &&
                    reader.ReadSingle(32) == 0 && reader.ReadSingle(52) == 0, "旧输入归零但保留目标");
                writer.Publish(NavigationTarget.None, 0, null);
                Require(reader.ReadInt32(8) == 0 && reader.ReadInt64(16) == 0, "停止输出立即使帧失效");
            }
            CheckPackage(NavigationTarget.Blender, "spacekat_navigation/", "__init__.py", "spacekat_bridge.py");
            CheckPackage(NavigationTarget.FreeCAD, "SpaceKatNavigation-FreeCAD/", "SpaceKatNavigation.FCMacro", "spacekat_bridge.py");
            CheckPackage(NavigationTarget.Rhino, "SpaceKatNavigation-Rhino/", "SpaceKatNavigation.py", "spacekat_bridge.py");
            CheckPackage(NavigationTarget.FusionNative, "SpaceKatFusion/", "SpaceKatFusion.py", "SpaceKatFusion.manifest", "camera.py", "orbit.py");
            VerifySolidWorksRotation(new Vector3D(1, 0, 0), new Vector3D(0, 1, 0), new Vector3D(0, 0, 1));
            VerifySolidWorksRotation(new Vector3D(-1, 0, 0), new Vector3D(0, 1, 0), new Vector3D(0, 0, -1));
            VerifySolidWorksRotation(new Vector3D(0, 1, 0), new Vector3D(0, 0, 1), new Vector3D(1, 0, 0));
            VerifySolidWorksRotation(new Vector3D(0, 0, 1), new Vector3D(1, 0, 0), new Vector3D(0, 1, 0));
            VerifySolidWorksPivot();
            VerifySolidWorksHorizonLock();
            VerifySolidWorksPivotMemory();
            VerifyFusionFlags();
            return "3D navigation: local transport, expiry, stop and four add-in packages passed.\r\n" +
                "SOLIDWORKS rotation: forward and backward pitch, yaw and roll through 360 degrees, preserving orbit center and scale.\r\n" +
                "SOLIDWORKS pivot: model centre when visible, surface under screen centre, on-screen selection, then fallback.\r\n" +
                "Horizon lock: SOLIDWORKS spin and tilt keep the horizon level; Fusion receives the lock flag at offset 824.\r\n" +
                "SOLIDWORKS pivot memory: kept while only turning, dropped after sufficient pan or zoom, untracked zoom, or a view moved by the mouse.\r\n";
        }

        private static void VerifySolidWorksHorizonLock()
        {
            double[] level = { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 };
            Vector3D spin = SolidWorksViewApi.HorizonRotation(level, 0, .02);
            Require((spin - new Vector3D(0, .02, 0)).Length < 1e-12, "地平线锁定：正视时左右转与屏幕竖轴一致");
            Vector3D tilt = SolidWorksViewApi.HorizonRotation(level, .03, 0);
            Require((tilt - new Vector3D(.03, 0, 0)).Length < 1e-12, "地平线锁定：前后翻绕屏幕横轴");
            Require(SolidWorksViewApi.HorizonRotation(level, 0, 0).Length == 0, "地平线锁定：无输入不旋转");

            double[] locked = (double[])level.Clone(), free = (double[])level.Clone();
            double[] lockedOffset = { 1, 2, -3 }, freeOffset = { 1, 2, -3 };
            var pivot = new Vector3D(.5, -.25, -2);
            double worst = 0;
            for (int i = 0; i < 400; i++)
            {
                // Tilt and spin together, the case where a free trackball slowly rolls the model.
                double t = i < 200 ? .013 : -.017, s = .021;
                SolidWorksViewApi.RotateViewTransform(locked, lockedOffset, SolidWorksViewApi.HorizonRotation(locked, t, s), pivot);
                SolidWorksViewApi.RotateViewTransform(free, freeOffset, new Vector3D(t, s, 0), pivot);
                worst = Math.Max(worst, Math.Abs(SolidWorksViewApi.Project(locked, new Vector3D(0, 1, 0)).X));
            }
            Require(worst < 1e-9, "地平线锁定：同时前翻和左右转，模型竖直轴始终不向左右歪");
            Require(Math.Abs(SolidWorksViewApi.Project(free, new Vector3D(0, 1, 0)).X) > 1e-3, "未锁定时同样操作会歪（对照）");
        }

        private static void VerifySolidWorksPivotMemory()
        {
            double[] basis = { 0, 1, 0, -1, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 };
            double[] offset = { -4, -8, -15 };
            using (var pose = new SolidWorksViewApi.ViewPose(null, null, basis, offset, 5, 10, false))
            {
                var model = new Vector3D(1.8, -.9, 3); // view (0.5, 1, 0): 5 px and 10 px from the screen centre
                Vector3D inView = pose.ToView(model);
                Require((pose.ToModel(inView) - model).Length < 1e-12, "SOLIDWORKS 视图坐标与模型坐标往返");

                var memory = new SolidWorksPivotMemory();
                memory.Remember(model, pose.Snapshot());
                for (int i = 0; i < 300; i++)
                {
                    // Turning only: the kept centre stays at the same place on screen.
                    SolidWorksViewApi.RotateViewTransform(pose.Basis, pose.Offset, new Vector3D(.01, .02, 0), inView);
                    memory.Moved(0);
                    memory.Wrote(pose.Snapshot());
                }
                memory.Check(pose);
                Require(memory.Usable && (pose.ToView(memory.Point.Value) - inView).Length < 1e-9,
                    "SOLIDWORKS 只旋转时下次推动沿用同一个旋转中心，且仍在屏幕原位");
                Require(pose.OnScreen(inView, 100, 100) && !pose.OnScreen(new Vector3D(6, 0, 0), 100, 100),
                    "SOLIDWORKS 判断保留的中心是否在画面内");

                double[] before = pose.Snapshot();
                pose.Pan(.001, 0);
                memory.Check(pose);
                Require(!memory.Usable && memory.Point == null, "SOLIDWORKS 视图被鼠标移动过时重新选旋转中心");

                pose.Pan(-.001, 0);
                memory.Remember(model, before);
                memory.Moved(.04);
                Require(memory.Usable, "SOLIDWORKS 平移不到 5% 屏高时保留");
                memory.Moved(.02);
                Require(!memory.Usable, "SOLIDWORKS 平移或缩放累计超过 5% 后重新选点");

                memory.Remember(model, before);
                // A mouse change before or after a short native zoom must not be accepted
                // as the helper's own view. Native zoom discards the old centre directly.
                pose.Offset[0] += .25;
                memory.ZoomedNatively();
                pose.Scale *= 1.01;
                memory.Check(pose);
                Require(!memory.Usable && memory.Point == null, "SOLIDWORKS 鼠标移动后原生缩放会清除旧中心");
                memory.Remember(model, pose.Snapshot());
                memory.ZoomedNatively();
                pose.Offset[1] += .25;
                memory.Check(pose);
                Require(!memory.Usable && memory.Point == null, "SOLIDWORKS 原生缩放后鼠标移动不会恢复旧中心");
                memory.Remember(new Vector3D(Double.NaN, 0, 0), before);
                Require(memory.Point == null, "SOLIDWORKS 不保留无效点");
            }
        }

        private static void VerifyFusionFlags()
        {
            string name = @"Local\SpaceKat.FusionInput.test." + Guid.NewGuid().ToString("N");
            float[] axes = { 0, 0, 1, 0, 0, 0 }, read = new float[6];
            using (var writer = new FusionNativeBridge(name, true))
            using (var reader = new FusionNativeBridge(name, false))
            using (var map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read))
            using (var raw = map.CreateViewAccessor(0, 832, MemoryMappedFileAccess.Read))
            {
                long sample, now = FusionNativeBridge.GetTickCount64();
                int flags;
                writer.Publish(now, axes, FusionNativeBridge.LockHorizonFlag);
                Require(reader.TryRead(FusionNativeBridge.GetTickCount64(), read, out sample, out flags) &&
                    flags == FusionNativeBridge.LockHorizonFlag && read[2] == 1, "Fusion 收到地平线锁定标志");
                // SpaceKatFusion.py maps 832 bytes and reads the flag at offset 824.
                Require(raw.ReadInt32(824) == 1, "Fusion 标志位于共享内存 824 字节处");
                writer.Publish(FusionNativeBridge.GetTickCount64(), axes);
                Require(reader.TryRead(FusionNativeBridge.GetTickCount64(), read, out sample, out flags) && flags == 0,
                    "关闭地平线锁定时标志清零");
            }
        }

        private static void VerifySolidWorksRotation(Vector3D axis, Vector3D before, Vector3D afterQuarterTurn)
        {
            // Start from a non-default view that pans the model away from the viewport center.
            double[] basis = { 0, 1, 0, -1, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 };
            double[] offset = { -4, -8, -15 };
            const double viewScale = 5;
            var center = new Vector3D(2, -1, 3);
            var pivot = new Vector3D(1, 2, 0);
            using (var pose = new SolidWorksViewApi.ViewPose(null, null, basis, offset, viewScale, 10, false))
            {
                double[] bounds = { 1.9, -1.1, 2.9, 2.1, -.9, 3.1 };
                Require((pose.RotationCenter(bounds, 100, 100) - pivot).Length < 1e-10, "SOLIDWORKS 模型完整可见时绕模型中心旋转");
                Require(pose.RotationCenter(bounds, 10, 10).Length < 1e-10, "SOLIDWORKS 放大后绕视图中心旋转");
            }
            Vector3D step = axis * (Math.PI / 120);
            Vector3D[] checkpoints = { afterQuarterTurn, -before, -afterQuarterTurn, before };
            for (int quarter = 0; quarter < checkpoints.Length; quarter++)
            {
                for (int i = 0; i < 60; i++) SolidWorksViewApi.RotateViewTransform(basis, offset, step, pivot);

                // Convert the initial view-space direction to model space, then back through the new orientation.
                Vector3D direction = SolidWorksViewApi.Project(basis, new Vector3D(before.Y, -before.X, before.Z));
                Require((direction - checkpoints[quarter]).Length < 1e-10, "SOLIDWORKS 绕屏幕轴连续旋转 " + (quarter + 1) * 90);
                Vector3D projected = SolidWorksViewApi.Project(basis, center) * viewScale +
                    new Vector3D(offset[0], offset[1], offset[2]);
                Require((projected - pivot).Length < 1e-10 && basis[12] == 1, "SOLIDWORKS 旋转中心和缩放保持稳定");
            }
        }

        private static void VerifySolidWorksPivot()
        {
            double[] basis = { 0, 1, 0, -1, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 };
            double[] offset = { -4, -8, -15 };
            // A 20 m model at scale 5 and 10 px per view unit cannot fit a 100 px viewport.
            double[] bounds = { -8, -9, -7, 12, 11, 13 };
            using (var pose = new SolidWorksViewApi.ViewPose(null, null, basis, offset, 5, 10, false))
            {
                Vector3D rayOrigin = new Vector3D(), rayDirection = new Vector3D();
                var surface = new Vector3D(1.5, 1.2, 4);
                Vector3D pivot = pose.RotationCenter(bounds, 100, 100,
                    delegate(Vector3D origin, Vector3D direction)
                    {
                        rayOrigin = origin;
                        rayDirection = direction;
                        return surface;
                    }, delegate { return new Vector3D(2, -1, 3); });
                Vector3D start = pose.ToView(rayOrigin), step = pose.ToView(rayOrigin + rayDirection) - start;
                Require(Math.Abs(start.X) < 1e-9 && Math.Abs(start.Y) < 1e-9, "SOLIDWORKS 射线穿过屏幕中心");
                Require(Math.Abs(step.X) < 1e-9 && Math.Abs(step.Y) < 1e-9 && step.Z < 0 && Math.Abs(rayDirection.Length - 1) < 1e-9,
                    "SOLIDWORKS 射线朝屏幕内");
                Vector3D centre = pose.ToView(new Vector3D(2, 1, 3));
                Require(start.Z > centre.Z + 5, "SOLIDWORKS 射线从模型前方出发");
                Require((pivot - pose.ToView(surface)).Length < 1e-9, "SOLIDWORKS 放大后绕屏幕中心下的模型表面");

                // No hit: the selection is used while it is on screen.
                var picked = new Vector3D(2.2, -1, 3); // view (1, 3): 10 px and 30 px from the screen centre
                pivot = pose.RotationCenter(bounds, 100, 100, delegate { return null; }, delegate { return picked; });
                Require((pivot - pose.ToView(picked)).Length < 1e-9, "SOLIDWORKS 射线未命中时绕屏幕上的选中点");
                pivot = pose.RotationCenter(bounds, 100, 100, delegate { return null; }, delegate { return new Vector3D(9, 9, 3); });
                Require(Math.Abs(pivot.X) < 1e-9 && Math.Abs(pivot.Y) < 1e-9 && Math.Abs(pivot.Z - centre.Z) < 1e-9,
                    "SOLIDWORKS 选中点在屏幕外时退回屏幕中心");

                pivot = pose.RotationCenter(null, 100, 100, null, delegate { return picked; });
                Require((pivot - pose.ToView(picked)).Length < 1e-9, "SOLIDWORKS 包围盒不可用时使用屏幕内选中点");
                pivot = pose.RotationCenter(new double[] { 0, 0, 0, Double.NaN, 1, 1 }, 100, 100,
                    null, delegate { return new Vector3D(9, 9, 3); });
                Require(pivot.Length < 1e-9, "SOLIDWORKS 包围盒无效且选中点不可见时退回视图中心");

                double[] small = { 1.9, -1.1, 2.9, 2.1, -.9, 3.1 };
                bool asked = false;
                pivot = pose.RotationCenter(small, 100, 100, delegate { asked = true; return surface; }, null);
                Require(!asked && (pivot - pose.ToView(new Vector3D(2, -1, 3))).Length < 1e-9,
                    "SOLIDWORKS 模型完整可见时绕模型中心，不做射线查询");
            }

            var origin0 = new Vector3D();
            var down = new Vector3D(0, 0, -1);
            Require(SolidWorksViewApi.NearestRayHit(new double[] { 0, 0, 1, 0, 0, -5, 0, 0, 1, 0, 0, -2 }, 2, origin0, down) ==
                new Vector3D(0, 0, -2), "SOLIDWORKS 取最近的命中点");
            Require(SolidWorksViewApi.NearestRayHit(new double[] { 0, 0, 1, 0, 0, -3, 0, 0, 1, 0, 0, 1, 0, 0, 4, 0, 0, 1 }, 2,
                origin0, down) == new Vector3D(0, 0, -3), "SOLIDWORKS 支持带法向的结果并忽略射线后方的点");
            Require(SolidWorksViewApi.NearestRayHit(new double[] { 0, 0, 1, 0, 0 }, 1, origin0, down) == null &&
                SolidWorksViewApi.NearestRayHit(null, 1, origin0, down) == null, "SOLIDWORKS 拒绝格式不对的命中结果");
            Require(SolidWorksViewApi.IsModelSpaceSelectionType(1) && SolidWorksViewApi.IsModelSpaceSelectionType(2) &&
                SolidWorksViewApi.IsModelSpaceSelectionType(3) && !SolidWorksViewApi.IsModelSpaceSelectionType(11),
                "SOLIDWORKS 仅接受模型几何的选中坐标");
            long gesture = SolidWorksNavigationOutput.NextRotationGesture(0, false, true);
            Require(gesture == 1 && SolidWorksNavigationOutput.NextRotationGesture(gesture, true, true) == gesture &&
                SolidWorksNavigationOutput.NextRotationGesture(gesture, false, true) != gesture,
                "SOLIDWORKS 旋转松开后重新开始使用新手势编号");
        }

        private static void CheckPackage(NavigationTarget target, string path, params string[] files)
        {
            using (var bytes = new MemoryStream())
            {
                NavigationBridge.ExportAddIn(bytes, target);
                bytes.Position = 0;
                using (var zip = new ZipArchive(bytes, ZipArchiveMode.Read))
                {
                    foreach (string file in files)
                    {
                        ZipArchiveEntry entry = zip.GetEntry(path + file);
                        Require(entry != null && entry.Length > 0, target + " 适配器文件 " + file);
                    }
                }
            }
        }

        private static void Require(bool passed, string description)
        {
            if (!passed) throw new InvalidOperationException("3D 导航自测失败：" + description);
        }
    }
}
