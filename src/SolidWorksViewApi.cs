using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows.Media.Media3D;

namespace SpaceKatMonitor
{
    internal sealed class SolidWorksViewApi : IDisposable
    {
        private readonly object _application;
        private readonly MethodInfo _commandInfo, _documentType, _activeSketch, _viewOnly, _viewHandle, _redraw;
        private readonly MethodInfo _zoom, _hasPerspective, _partBox, _assemblyBox, _rotateAboutAxis;
        private readonly PropertyInfo _activeDocument, _activeView, _transform, _transformData;
        private readonly PropertyInfo _orientation, _translation, _vectorData, _scale;
        private readonly PropertyInfo _translationArray;
        // Optional pivot lookups. A missing member only disables that rule.
        private readonly MethodInfo _partBodies, _rayIntersections, _rayPoints, _selectionCount, _selectionPoint, _selectionType;
        private readonly PropertyInfo _extension, _selectionManager;
        private bool? _arrayReadSupported, _arrayWriteSupported;
        private const int SolidBody = 0; // swBodyType_e.swSolidBody
        private const double RayHitRadius = 1e-6; // metres

        private SolidWorksViewApi(Assembly interop, object application)
        {
            _application = application;
            Type app = ApiType(interop, "ISldWorks");
            Type doc = ApiType(interop, "IModelDoc2");
            Type view = ApiType(interop, "IModelView");
            _activeDocument = app.GetProperty("IActiveDoc2");
            _commandInfo = app.GetMethod("GetRunningCommandInfo");
            _documentType = doc.GetMethod("GetType");
            _activeSketch = doc.GetMethod("GetActiveSketch2");
            _viewOnly = doc.GetMethod("IsOpenedViewOnly");
            _activeView = doc.GetProperty("IActiveView");
            _redraw = doc.GetMethod("GraphicsRedraw2");
            _viewHandle = view.GetMethod("GetViewHWndx64");
            _transform = view.GetProperty("Transform");
            _transformData = ApiType(interop, "IMathTransform").GetProperty("ArrayData");
            _zoom = view.GetMethod("ZoomByFactor");
            _hasPerspective = view.GetMethod("HasPerspective");
            _rotateAboutAxis = view.GetMethod("RotateAboutAxis");
            _partBox = ApiType(interop, "IPartDoc").GetMethod("GetPartBox");
            _assemblyBox = ApiType(interop, "IAssemblyDoc").GetMethod("GetBox");
            _orientation = view.GetProperty("Orientation3");
            _translation = view.GetProperty("Translation3");
            _vectorData = ApiType(interop, "IMathVector").GetProperty("ArrayData");
            _translationArray = view.GetProperty("Translation2");
            _scale = view.GetProperty("Scale2");

            _partBodies = OptionalMethod(ApiType(interop, "IPartDoc"), "GetBodies2", 2);
            _extension = doc.GetProperty("Extension");
            // IModelDocExtension::RayIntersections needs SOLIDWORKS 2018 SP02 or later.
            _rayIntersections = OptionalMethod(interop.GetType("SolidWorks.Interop.sldworks.IModelDocExtension", false),
                "RayIntersections", 7);
            _rayPoints = OptionalMethod(doc, "GetRayIntersectionsPoints", 0);
            _selectionManager = doc.GetProperty("SelectionManager");
            Type selection = interop.GetType("SolidWorks.Interop.sldworks.ISelectionMgr", false);
            _selectionCount = OptionalMethod(selection, "GetSelectedObjectCount2", 1);
            _selectionPoint = OptionalMethod(selection, "GetSelectionPoint2", 2);
            _selectionType = OptionalMethod(selection, "GetSelectedObjectType3", 2);
        }

        private static MethodInfo OptionalMethod(Type type, string name, int parameters)
        {
            if (type == null) return null;
            foreach (MethodInfo method in type.GetMethods())
                if (method.Name == name && method.GetParameters().Length == parameters) return method;
            return null;
        }

        private static bool LookupFailed(Exception error)
        {
            Exception cause = error is TargetInvocationException && error.InnerException != null ? error.InnerException : error;
            return cause is COMException || cause is InvalidCastException || cause is ArgumentException ||
                cause is NotImplementedException || cause is NotSupportedException || cause is InvalidComObjectException;
        }

        /// <summary>
        /// Nearest point where a model-space ray meets a solid body of the active part, or null.
        /// Assemblies return null: gathering every component body out of process would stall the view.
        /// </summary>
        internal Vector3D? PartRayHit(object document, int documentType, Vector3D origin, Vector3D direction)
        {
            if (documentType != 1 || _partBodies == null || _extension == null || _rayIntersections == null || _rayPoints == null)
                return null;
            object bodies = null, extension = null;
            try
            {
                bodies = _partBodies.Invoke(document, new object[] { SolidBody, true });
                var list = bodies as object[];
                if (list == null || list.Length == 0) return null;
                extension = _extension.GetValue(document);
                if (extension == null) return null;
                int count = (int)_rayIntersections.Invoke(extension, new object[] { bodies,
                    new[] { origin.X, origin.Y, origin.Z }, new[] { direction.X, direction.Y, direction.Z },
                    0, RayHitRadius, 0.0, false });
                if (count <= 0) return null;
                return NearestRayHit(_rayPoints.Invoke(document, null) as double[], count, origin, direction);
            }
            catch (Exception error)
            {
                if (!LookupFailed(error)) throw;
                return null;
            }
            finally
            {
                var list = bodies as object[];
                if (list != null) foreach (object body in list) Release(body);
                Release(extension);
            }
        }

        /// <summary>Picks the closest hit in front of the ray from GetRayIntersectionsPoints output.</summary>
        internal static Vector3D? NearestRayHit(double[] points, int count, Vector3D origin, Vector3D direction)
        {
            // Each hit is body, ray, type, x, y, z, followed by nx, ny, nz when normals were requested.
            if (points == null || count <= 0 || points.Length % count != 0) return null;
            int stride = points.Length / count;
            if (stride != 6 && stride != 9) return null;
            Vector3D? best = null;
            double bestDistance = Double.PositiveInfinity;
            for (int i = 0; i + 5 < points.Length; i += stride)
            {
                var point = new Vector3D(points[i + 3], points[i + 4], points[i + 5]);
                if (!Finite(point)) continue;
                double distance = Vector3D.DotProduct(point - origin, direction);
                if (distance < 0 || distance >= bestDistance) continue;
                best = point;
                bestDistance = distance;
            }
            return best;
        }

        /// <summary>Model-space point where the user last picked a selection, or null.</summary>
        internal Vector3D? SelectionPoint(object document)
        {
            if (_selectionManager == null || _selectionCount == null || _selectionPoint == null || _selectionType == null) return null;
            object manager = null;
            try
            {
                manager = _selectionManager.GetValue(document);
                if (manager == null) return null;
                int count = (int)_selectionCount.Invoke(manager, new object[] { -1 });
                if (count <= 0) return null;
                int type = (int)_selectionType.Invoke(manager, new object[] { count, -1 });
                if (!IsModelSpaceSelectionType(type)) return null;
                var values = _selectionPoint.Invoke(manager, new object[] { count, -1 }) as double[];
                if (values == null || values.Length < 3) return null;
                var point = new Vector3D(values[0], values[1], values[2]);
                // GetSelectionPoint2 does not distinguish a valid origin from an unspecified
                // programmatic selection at the origin. Preserve the documented point.
                return Finite(point) ? (Vector3D?)point : null;
            }
            catch (Exception error)
            {
                if (!LookupFailed(error)) throw;
                return null;
            }
            finally { Release(manager); }
        }

        // swSelectType_e: edges, faces and vertices have model-space selection points.
        private const int SelectedEdge = 1, SelectedFace = 2, SelectedVertex = 3;
        internal static bool IsModelSpaceSelectionType(int type)
        {
            return type == SelectedEdge || type == SelectedFace || type == SelectedVertex;
        }

        private static bool Finite(Vector3D v)
        {
            return !Double.IsNaN(v.X) && !Double.IsNaN(v.Y) && !Double.IsNaN(v.Z) &&
                !Double.IsInfinity(v.X) && !Double.IsInfinity(v.Y) && !Double.IsInfinity(v.Z);
        }

        internal static SolidWorksViewApi Connect(int pid, out IntPtr frame)
        {
            frame = IntPtr.Zero;
            object instance = FindInstance(pid);
            if (instance == null) return null;
            try
            {
                string applicationPath;
                using (Process process = Process.GetProcessById(pid))
                    applicationPath = process.MainModule.FileName;
                // Use the running application's own interop library. The typed interfaces
                // include the 64-bit window getters that late binding cannot invoke.
                string path = Path.Combine(Path.GetDirectoryName(applicationPath), "SolidWorks.Interop.sldworks.dll");
                Assembly interop = Assembly.LoadFrom(path);
                Type app = ApiType(interop, "ISldWorks");
                if ((int)app.GetMethod("GetProcessID").Invoke(instance, null) != pid) return null;

                object main = app.GetMethod("IFrameObject").Invoke(instance, null);
                try
                {
                    if (main == null) return null;
                    frame = new IntPtr((long)ApiType(interop, "IFrame").GetMethod("GetHWndx64").Invoke(main, null));
                    if (frame == IntPtr.Zero) return null;
                }
                finally { Release(main); }
                var connection = new SolidWorksViewApi(interop, instance);
                instance = null;
                return connection;
            }
            finally { Release(instance); }
        }

        private static object FindInstance(int pid)
        {
            IRunningObjectTable table = null;
            IBindCtx context = null;
            IEnumMoniker entries = null;
            string expected = "SolidWorks_PID_" + pid.ToString(CultureInfo.InvariantCulture);
            try
            {
                Marshal.ThrowExceptionForHR(GetRunningObjectTable(0, out table));
                Marshal.ThrowExceptionForHR(CreateBindCtx(0, out context));
                table.EnumRunning(out entries);
                var current = new IMoniker[1];
                while (entries.Next(1, current, IntPtr.Zero) == 0)
                {
                    try
                    {
                        string name;
                        try { current[0].GetDisplayName(context, null, out name); }
                        catch (COMException) { continue; }
                        if (!String.Equals(name, expected, StringComparison.OrdinalIgnoreCase)) continue;
                        object instance;
                        if (table.GetObject(current[0], out instance) == 0) return instance;
                        Release(instance);
                        break;
                    }
                    finally { Release(current[0]); }
                }
            }
            finally
            {
                Release(entries);
                Release(context);
                Release(table);
            }
            // Older releases may expose only the generic object. Connect verifies its PID.
            try { return Marshal.GetActiveObject("SldWorks.Application"); }
            catch (COMException error)
            {
                if (error.ErrorCode == unchecked((int)0x800401E3)) return null;
                throw;
            }
        }

        private static Type ApiType(Assembly interop, string name)
        {
            return interop.GetType("SolidWorks.Interop.sldworks." + name, true);
        }

        internal object ActiveDocument() { return _activeDocument.GetValue(_application); }
        internal int DocumentType(object document) { return (int)_documentType.Invoke(document, null); }
        internal object ActiveView(object document) { return _activeView.GetValue(document); }
        internal IntPtr ViewHandle(object view) { return new IntPtr((long)_viewHandle.Invoke(view, null)); }

        internal bool IsCommandActive()
        {
            object[] values = { 0, null, false };
            _commandInfo.Invoke(_application, values);
            return (bool)values[2];
        }

        internal bool IsEditingSketch(object document)
        {
            object sketch = _activeSketch.Invoke(document, null);
            Release(sketch);
            return sketch != null;
        }

        internal bool IsViewOnly(object document) { return (bool)_viewOnly.Invoke(document, null); }

        internal ViewPose ReadPose(object view)
        {
            object orientation = null, translation = null, transform = null;
            try
            {
                orientation = _orientation.GetValue(view);
                translation = _translation.GetValue(view);
                transform = _transform.GetValue(view);
                var basis = orientation == null ? null : _transformData.GetValue(orientation) as double[];
                var offset = translation == null ? null : _vectorData.GetValue(translation) as double[];
                var projection = transform == null ? null : _transformData.GetValue(transform) as double[];
                double scale = (double)_scale.GetValue(view);
                if (basis == null || basis.Length != 16 || offset == null || offset.Length != 3 ||
                    projection == null || projection.Length != 16 || !Positive(scale) || !Positive(Math.Abs(projection[12])))
                    return null;

                var pose = new ViewPose(orientation, translation, basis, offset, scale, Math.Abs(projection[12]) / scale,
                    (bool)_hasPerspective.Invoke(view, null));
                orientation = translation = null;
                return pose;
            }
            finally
            {
                Release(transform);
                Release(translation);
                Release(orientation);
            }
        }

        internal void Zoom(object view, double factor) { _zoom.Invoke(view, new object[] { factor }); }

        internal double ViewScale(object view) { return (double)_scale.GetValue(view); }

        internal bool ReadZoomedPose(object view, ViewPose pose)
        {
            double scale = ViewScale(view);
            if (!Positive(scale)) return false;
            double[] offset;
            if (_translationArray != null && _translationArray.CanRead && !pose.Perspective && _arrayReadSupported != false)
            {
                double[] array = ReadTranslationArray(view);
                if (_arrayReadSupported == true && array != null)
                    offset = array;
                else
                {
                    offset = ReadTranslation(view);
                    // Compare with the current documented API before using the legacy array.
                    _arrayReadSupported = SameOffset(array, offset);
                }
            }
            else
                offset = ReadTranslation(view);
            if (offset == null) return false;
            Array.Copy(offset, pose.Offset, 3);
            pose.Scale = scale;
            return true;
        }

        private double[] ReadTranslation(object view)
        {
            object translation = _translation.GetValue(view);
            try
            {
                return translation == null ? null : ValidOffset(_vectorData.GetValue(translation));
            }
            finally { Release(translation); }
        }

        private double[] ReadTranslationArray(object view)
        {
            try { return ValidOffset(_translationArray.GetValue(view)); }
            catch (TargetInvocationException error)
            {
                if (!ArrayAccessUnavailable(error)) throw;
                return null;
            }
        }

        private bool WriteTranslationArray(object view, double[] offset)
        {
            // Confirm the first observable change. A no-op cannot prove that the setter works.
            if (!_arrayWriteSupported.HasValue && SameOffset(ReadTranslation(view), offset)) return true;
            try { _translationArray.SetValue(view, offset); }
            catch (TargetInvocationException error)
            {
                if (!ArrayAccessUnavailable(error)) throw;
                _arrayWriteSupported = false;
                return false;
            }
            if (!_arrayWriteSupported.HasValue)
                _arrayWriteSupported = SameOffset(ReadTranslation(view), offset);
            return _arrayWriteSupported.Value;
        }

        private static double[] ValidOffset(object value)
        {
            double[] offset = value as double[];
            if (offset == null || offset.Length != 3) return null;
            foreach (double component in offset)
                if (Double.IsNaN(component) || Double.IsInfinity(component)) return null;
            return offset;
        }

        private static bool SameOffset(double[] first, double[] second)
        {
            if (first == null || second == null) return false;
            for (int i = 0; i < 3; i++)
                if (Math.Abs(first[i] - second[i]) > 1e-9) return false;
            return true;
        }

        private static bool ArrayAccessUnavailable(TargetInvocationException error)
        {
            Exception cause = error.GetBaseException();
            if (cause is NotImplementedException || cause is NotSupportedException) return true;
            var com = cause as COMException;
            if (com == null) return false;
            const int NotImplemented = unchecked((int)0x80004001);
            const int NoInterface = unchecked((int)0x80004002);
            const int MemberNotFound = unchecked((int)0x80020003);
            const int InvalidArgument = unchecked((int)0x80070057);
            return com.ErrorCode == NotImplemented || com.ErrorCode == NoInterface ||
                com.ErrorCode == MemberNotFound || com.ErrorCode == InvalidArgument;
        }

        internal double[] ModelBounds(object document, int documentType)
        {
            MethodInfo method = documentType == 1 ? _partBox : _assemblyBox;
            if (method == null) return null;
            try
            {
                return method.Invoke(document, documentType == 1 ? new object[] { true } : new object[] { 0 }) as double[];
            }
            catch (Exception error)
            {
                if (!LookupFailed(error)) throw;
                return null;
            }
        }

        internal bool WritePose(object view, ViewPose pose, bool rotated, Func<bool> canMove)
        {
            if (rotated) _transformData.SetValue(pose.Orientation, pose.Basis);
            _vectorData.SetValue(pose.Translation, pose.Offset);
            if (!canMove()) return false;

            if (rotated) _orientation.SetValue(view, pose.Orientation);
            _translation.SetValue(view, pose.Translation);
            return true;
        }

        internal bool WriteRotation(object view, ViewPose pose, Vector3D radians, Vector3D pivotInView,
            Func<bool> canMove)
        {
            if (_rotateAboutAxis == null || pose.Perspective)
            {
                RotateViewTransform(pose.Basis, pose.Offset, radians, pivotInView);
                return WritePose(view, pose, true, canMove);
            }

            double angle = radians.Length;
            Vector3D axis = ToModelVector(pose.Basis, radians / angle);
            var offset = new Vector3D(pose.Offset[0], pose.Offset[1], pose.Offset[2]);
            Vector3D pivot = ToModelVector(pose.Basis, (pivotInView - offset) / pose.Scale);

            // The native call matches the orientation. Write the matching translation to keep the orbit center fixed.
            RotateViewTransform(pose.Basis, pose.Offset, radians, pivotInView);
            bool writeArray = _arrayReadSupported == true && _translationArray.CanWrite && _arrayWriteSupported != false;
            if (!writeArray) _vectorData.SetValue(pose.Translation, pose.Offset);
            if (!canMove()) return false;
            _rotateAboutAxis.Invoke(view, new object[] { angle, pivot.X, pivot.Y, pivot.Z, axis.X, axis.Y, axis.Z });
            if (writeArray)
            {
                if (WriteTranslationArray(view, pose.Offset)) return true;
                _vectorData.SetValue(pose.Translation, pose.Offset);
            }
            _translation.SetValue(view, pose.Translation);
            return true;
        }

        private static Vector3D ToModelVector(double[] basis, Vector3D viewVector)
        {
            // The orientation is orthonormal, so its transpose maps view vectors into model space.
            return new Vector3D(
                basis[0] * viewVector.X + basis[1] * viewVector.Y + basis[2] * viewVector.Z,
                basis[3] * viewVector.X + basis[4] * viewVector.Y + basis[5] * viewVector.Z,
                basis[6] * viewVector.X + basis[7] * viewVector.Y + basis[8] * viewVector.Z);
        }

        internal static void RotateViewTransform(double[] basis, double[] offset, Vector3D radians, Vector3D pivotInView)
        {
            // SOLIDWORKS uses row vectors. Append the incremental rotation in view space.
            Matrix3D rotation = Matrix3D.Identity;
            rotation.Rotate(new Quaternion(radians, radians.Length * (180 / Math.PI)));
            for (int row = 0; row < 9; row += 3)
            {
                Vector3D axis = rotation.Transform(new Vector3D(basis[row], basis[row + 1], basis[row + 2]));
                basis[row] = axis.X;
                basis[row + 1] = axis.Y;
                basis[row + 2] = axis.Z;
            }

            Vector3D translation = new Vector3D(offset[0], offset[1], offset[2]);
            Vector3D centerOffset = pivotInView + rotation.Transform(translation - pivotInView);
            offset[0] = centerOffset.X;
            offset[1] = centerOffset.Y;
            offset[2] = centerOffset.Z;
        }

        /// <summary>
        /// One view-space rotation vector (radians) for horizon lock: spin about the
        /// model's vertical axis (+Y), then tilt about the screen's horizontal axis.
        /// Each part leaves a level horizon level, so the combination does too.
        /// The vertical axis is flipped when the model is upside down so the spin
        /// direction on screen matches the cap.
        /// </summary>
        internal static Vector3D HorizonRotation(double[] basis, double tilt, double spin)
        {
            Vector3D vertical = Project(basis, new Vector3D(0, 1, 0));
            if (vertical.Length < 1e-12 || Double.IsNaN(vertical.Length)) return new Vector3D(tilt, 0, 0);
            vertical.Normalize();
            if (vertical.Y < 0) vertical = -vertical;
            Quaternion spinTurn = spin == 0 ? Quaternion.Identity : new Quaternion(vertical, spin * (180 / Math.PI));
            Quaternion tiltTurn = tilt == 0 ? Quaternion.Identity : new Quaternion(new Vector3D(1, 0, 0), tilt * (180 / Math.PI));
            Quaternion both = tiltTurn * spinTurn;
            if (both.IsIdentity) return new Vector3D();
            double angle = both.Angle;
            if (angle > 180) angle -= 360;
            if (Math.Abs(angle) < 1e-12) return new Vector3D();
            return both.Axis * (angle * (Math.PI / 180));
        }

        internal static Vector3D Project(double[] basis, Vector3D point)
        {
            return new Vector3D(point.X * basis[0] + point.Y * basis[3] + point.Z * basis[6],
                point.X * basis[1] + point.Y * basis[4] + point.Z * basis[7],
                point.X * basis[2] + point.Y * basis[5] + point.Z * basis[8]);
        }

        internal sealed class ViewPose : IDisposable
        {
            internal readonly object Orientation, Translation;
            internal readonly double[] Basis, Offset;
            internal readonly double ViewUnitsToPixels;
            internal readonly bool Perspective;
            internal double Scale;

            internal ViewPose(object orientation, object translation, double[] basis, double[] offset,
                double scale, double viewUnitsToPixels, bool perspective)
            {
                Orientation = orientation;
                Translation = translation;
                Basis = basis;
                Offset = offset;
                Scale = scale;
                ViewUnitsToPixels = viewUnitsToPixels;
                Perspective = perspective;
            }

            internal Vector3D RotationCenter(double[] bounds, int width, int height)
            {
                return RotationCenter(bounds, width, height, null, null);
            }

            /// <summary>
            /// Auto pivot in view coordinates, chosen once when a rotation starts:
            /// the model centre while the whole model fits on screen; otherwise the model
            /// surface under the screen centre (rayHit, model space); otherwise the last
            /// selected point if it is on screen (selection, model space); otherwise the
            /// screen centre at the depth of the model centre.
            /// </summary>
            internal Vector3D RotationCenter(double[] bounds, int width, int height,
                Func<Vector3D, Vector3D, Vector3D?> rayHit, Func<Vector3D?> selection)
            {
                bool validBounds = bounds != null && bounds.Length == 6;
                if (validBounds)
                    foreach (double value in bounds)
                        if (Double.IsNaN(value) || Double.IsInfinity(value)) { validBounds = false; break; }
                if (!validBounds)
                {
                    // With no bounds, a screen-visible selection remains useful. Otherwise
                    // retain the previous screen-centre fallback at view depth zero.
                    Vector3D? picked = selection == null ? null : selection();
                    if (picked.HasValue && Finite(picked.Value))
                    {
                        Vector3D selectedView = ToView(picked.Value);
                        if (Math.Abs(selectedView.X) * ViewUnitsToPixels <= width * .5 &&
                            Math.Abs(selectedView.Y) * ViewUnitsToPixels <= height * .5) return selectedView;
                    }
                    return new Vector3D();
                }
                Vector3D center = new Vector3D((bounds[0] + bounds[3]) * .5, (bounds[1] + bounds[4]) * .5,
                    (bounds[2] + bounds[5]) * .5);
                Vector3D inView = ToView(center);
                // Preserve the existing perspective orbit; the orthographic ray below
                // does not represent a perspective camera.
                if (Perspective) return inView;

                double x = Math.Abs(bounds[3] - bounds[0]) * .5;
                double y = Math.Abs(bounds[4] - bounds[1]) * .5;
                double z = Math.Abs(bounds[5] - bounds[2]) * .5;
                double halfWidth = (x * Math.Abs(Basis[0]) + y * Math.Abs(Basis[3]) + z * Math.Abs(Basis[6])) * Scale;
                double halfHeight = (x * Math.Abs(Basis[1]) + y * Math.Abs(Basis[4]) + z * Math.Abs(Basis[7])) * Scale;
                bool fits = (Math.Abs(inView.X) + halfWidth) * ViewUnitsToPixels <= width * .5 &&
                    (Math.Abs(inView.Y) + halfHeight) * ViewUnitsToPixels <= height * .5;
                if (fits) return inView;

                if (rayHit != null)
                {
                    Vector3D origin, direction;
                    ScreenRay(center, 2 * Math.Sqrt(x * x + y * y + z * z), out origin, out direction);
                    Vector3D? hit = rayHit(origin, direction);
                    if (hit.HasValue && Finite(hit.Value)) return ToView(hit.Value);
                }
                if (selection != null)
                {
                    Vector3D? picked = selection();
                    if (picked.HasValue && Finite(picked.Value))
                    {
                        Vector3D view = ToView(picked.Value);
                        if (Math.Abs(view.X) * ViewUnitsToPixels <= width * .5 &&
                            Math.Abs(view.Y) * ViewUnitsToPixels <= height * .5) return view;
                    }
                }
                return new Vector3D(0, 0, inView.Z);
            }

            /// <summary>Model-space point to view coordinates (screen centre at X = Y = 0).</summary>
            internal Vector3D ToView(Vector3D model)
            {
                return Project(Basis, model) * Scale + new Vector3D(Offset[0], Offset[1], Offset[2]);
            }

            /// <summary>
            /// Model-space ray through the screen centre, pointing into the screen and starting
            /// in front of the model. View +Z points at the viewer, as in the front view.
            /// </summary>
            internal void ScreenRay(Vector3D modelCenter, double modelDiagonal, out Vector3D origin, out Vector3D direction)
            {
                direction = ToModelVector(Basis, new Vector3D(0, 0, -1));
                Vector3D onAxis = ToModelVector(Basis, new Vector3D(-Offset[0], -Offset[1], -Offset[2]) / Scale);
                double along = Vector3D.DotProduct(modelCenter - onAxis, direction);
                origin = onAxis + direction * (along - Math.Max(modelDiagonal, 1e-6));
            }

            internal void Pan(double x, double y)
            {
                Offset[0] += x;
                Offset[1] += y;
            }

            internal Vector3D ToModel(Vector3D inView)
            {
                return ToModelVector(Basis, (inView - new Vector3D(Offset[0], Offset[1], Offset[2])) / Scale);
            }

            internal bool OnScreen(Vector3D inView, int width, int height)
            {
                return Finite(inView) && Math.Abs(inView.X) * ViewUnitsToPixels <= width * .5 &&
                    Math.Abs(inView.Y) * ViewUnitsToPixels <= height * .5;
            }

            /// <summary>Orientation, translation and scale, to tell this helper's own writes from a mouse move.</summary>
            internal double[] Snapshot()
            {
                var view = new double[13];
                Array.Copy(Basis, view, 9);
                Array.Copy(Offset, 0, view, 9, 3);
                view[12] = Scale;
                return view;
            }

            internal bool Matches(double[] view)
            {
                if (view == null || view.Length != 13) return false;
                double[] now = Snapshot();
                for (int i = 0; i < 13; i++)
                    if (Math.Abs(now[i] - view[i]) > 1e-6 * Math.Max(1, Math.Max(Math.Abs(now[i]), Math.Abs(view[i])))) return false;
                return true;
            }

            public void Dispose()
            {
                Release(Translation);
                Release(Orientation);
            }
        }

        private static bool Positive(double value) { return value > 1e-9 && !Double.IsInfinity(value); }

        internal void Redraw(object doc) { _redraw.Invoke(doc, null); }

        public void Dispose() { Release(_application); }

        internal static void Release(object value)
        {
            if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }

        [DllImport("ole32.dll")] private static extern int GetRunningObjectTable(uint reserved, out IRunningObjectTable table);
        [DllImport("ole32.dll")] private static extern int CreateBindCtx(uint reserved, out IBindCtx context);
    }
}
