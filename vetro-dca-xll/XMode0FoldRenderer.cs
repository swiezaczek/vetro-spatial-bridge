// SPDX-License-Identifier: LGPL-2.1-or-later
// Zero-allocation port of harletty-bridge/dca/src/dcadec/xrender.rs:
// 3D convex-hull VBAP + virtual speaker ring fold for DTS:X mode-0 unstated object folds.

using System;
using System.Runtime.CompilerServices;

namespace VetroDcaXll
{
    public sealed unsafe class XMode0FoldRenderer
    {
        private const int MaxReal = XMetadata.ReferenceChannels;
        private const int MaxPoints = 3 * MaxReal;
        private const int MaxTriangles = 256;
        private const double Epsilon = 1e-6;
        private const double HullSlack = 1.000001;
        private const double InvSqrt2 = 0.7071067811865475244;

        private struct Vec3
        {
            public double X, Y, Z;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vec3(double x, double y, double z) { X = x; Y = y; Z = z; }
        }

        private struct Triangle
        {
            public int V0, V1, V2;
            public Vec3 Inv0, Inv1, Inv2;
        }

        private struct CachedRender
        {
            public bool Valid;
            public double Azimuth;
            public double Elevation;
            public bool Direct;
            public unsafe fixed float Gains[8];
        }

        // Pre-allocated hull state (rebuilt only on reference layout change -> 0 B/frame GC!)
        private readonly byte[] _layout = new byte[MaxReal];
        private int _layoutCount;
        private bool _hasHull;
        private readonly int[] _columns = new int[MaxReal];
        private int _real;
        private int _pointCount;
        private readonly int[] _under = new int[MaxPoints];
        private readonly double[] _fold = new double[MaxPoints * MaxReal];
        private readonly Triangle[] _triangles = new Triangle[MaxTriangles];
        private int _triangleCount;

        // Scratch arrays for zero-GC panning
        private readonly double[] _vbapOut = new double[MaxPoints];
        private readonly double[] _panOut = new double[MaxReal];
        private readonly float[] _targetScratch = new float[MaxReal];
        private readonly float[] _startScratch = new float[MaxReal];

        private readonly CachedRender[] _rendered = new CachedRender[XMetadata.MaxSources];
        private ushort _primed;

        public void Reset()
        {
            for (int i = 0; i < _rendered.Length; i++) _rendered[i] = default;
            _primed = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TrySpeakerAzimuth(byte speaker, out double az)
        {
            switch (speaker)
            {
                case 0: az = 0.0; return true;
                case 1: az = -30.0; return true;
                case 2: az = 30.0; return true;
                case 3: az = -90.0; return true;
                case 4: az = 90.0; return true;
                case 6: az = 180.0; return true;
                case 7: az = -150.0; return true;
                case 8: az = 150.0; return true;
                default: az = 0.0; return false;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vec3 Direction(double azimuthDeg, double elevationDeg)
        {
            double a = azimuthDeg * (Math.PI / 180.0);
            double e = elevationDeg * (Math.PI / 180.0);
            double ce = Math.Cos(e);
            return new Vec3(Math.Sin(a) * ce, Math.Sin(e), -Math.Cos(a) * ce);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vec3 Cross(Vec3 a, Vec3 b) =>
            new Vec3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double Hypot(double a, double b) => Math.Sqrt(a * a + b * b);

        private static bool TryMakeTriangle(Vec3[] pts, int i, int j, int k, out Triangle tri)
        {
            tri = default;
            Vec3 a = pts[i], b = pts[j], c = pts[k];
            Vec3 bc = Cross(b, c);
            double det = Dot(a, bc);
            if (Math.Abs(det) <= Epsilon) return false;
            Vec3 ca = Cross(c, a);
            Vec3 ab = Cross(a, b);
            double invDet = 1.0 / det;
            tri.V0 = i; tri.V1 = j; tri.V2 = k;
            tri.Inv0 = new Vec3(bc.X * invDet, bc.Y * invDet, bc.Z * invDet);
            tri.Inv1 = new Vec3(ca.X * invDet, ca.Y * invDet, ca.Z * invDet);
            tri.Inv2 = new Vec3(ab.X * invDet, ab.Y * invDet, ab.Z * invDet);
            return true;
        }

        private bool BuildHull(ReadOnlySpan<byte> refSpeakers)
        {
            _hasHull = false;
            _real = 0;
            _triangleCount = 0;
            double[] azimuths = new double[MaxReal];
            for (int col = 0; col < refSpeakers.Length; col++)
            {
                if (TrySpeakerAzimuth(refSpeakers[col], out double az))
                {
                    if (_real >= MaxReal) return false;
                    _columns[_real] = col;
                    azimuths[_real] = az;
                    _real++;
                }
            }
            if (_real < 3) return false;

            Vec3[] pts = new Vec3[MaxPoints];
            for (int r = 0; r < _real; r++)
            {
                pts[r] = Direction(azimuths[r], 0.0);
                pts[_real + r] = Direction(azimuths[r], 45.0);
                pts[2 * _real + r] = Direction(azimuths[r], -45.0);
                _under[_real + r] = r;
                _under[2 * _real + r] = r;
            }
            _pointCount = 3 * _real;

            for (int i = 0; i < _pointCount; i++)
            {
                for (int j = i + 1; j < _pointCount; j++)
                {
                    for (int k = j + 1; k < _pointCount; k++)
                    {
                        double y0 = pts[i].Y, y1 = pts[j].Y, y2 = pts[k].Y;
                        bool upper = y0 >= -Epsilon && y1 >= -Epsilon && y2 >= -Epsilon;
                        bool lower = y0 <= Epsilon && y1 <= Epsilon && y2 <= Epsilon;
                        if (!upper && !lower) continue;
                        if (!TryMakeTriangle(pts, i, j, k, out Triangle tri)) continue;

                        bool onHull = true;
                        for (int m = 0; m < _pointCount; m++)
                        {
                            Vec3 p = pts[m];
                            if (upper && !lower && p.Y < -Epsilon) continue;
                            if (lower && !upper && p.Y > Epsilon) continue;
                            double sum = Dot(tri.Inv0, p) + Dot(tri.Inv1, p) + Dot(tri.Inv2, p);
                            if (sum > HullSlack) { onHull = false; break; }
                        }
                        if (onHull)
                        {
                            if (_triangleCount >= MaxTriangles) return false;
                            _triangles[_triangleCount++] = tri;
                        }
                    }
                }
            }

            double[] rowTmp = new double[MaxReal];
            for (int r = 0; r < _real; r++)
            {
                if (!TryComputeFoldRow(azimuths[r], rowTmp)) return false;
                int baseUp = (_real + r) * MaxReal;
                int baseDn = (2 * _real + r) * MaxReal;
                for (int c = 0; c < _real; c++)
                {
                    _fold[baseUp + c] = rowTmp[c];
                    _fold[baseDn + c] = rowTmp[c];
                }
            }
            _hasHull = true;
            return true;
        }

        private bool TryVbap(Vec3 p)
        {
            for (int i = 0; i < _pointCount; i++) _vbapOut[i] = 0.0;
            double total = 0.0;
            for (int t = 0; t < _triangleCount; t++)
            {
                ref Triangle tri = ref _triangles[t];
                double g0 = Dot(tri.Inv0, p);
                double g1 = Dot(tri.Inv1, p);
                double g2 = Dot(tri.Inv2, p);
                if (g0 < -Epsilon || g1 < -Epsilon || g2 < -Epsilon) continue;
                int pos = (g0 > Epsilon ? 1 : 0) + (g1 > Epsilon ? 1 : 0) + (g2 > Epsilon ? 1 : 0);
                double w = pos == 2 ? 0.5 : 1.0;
                total += w;
                _vbapOut[tri.V0] += w * g0;
                _vbapOut[tri.V1] += w * g1;
                _vbapOut[tri.V2] += w * g2;
            }
            if (total <= 0.0) return false;
            if (total > 1.0)
            {
                double inv = 1.0 / total;
                for (int i = 0; i < _pointCount; i++) _vbapOut[i] *= inv;
            }
            return true;
        }

        private bool TryComputeFoldRow(double azimuth, double[] row)
        {
            for (int i = 0; i < _real; i++) row[i] = 0.0;
            double* offsets = stackalloc double[3] { -45.0, 0.0, 45.0 };
            double* weights = stackalloc double[3] { InvSqrt2, 1.0, InvSqrt2 };
            for (int s = 0; s < 3; s++)
            {
                if (!TryVbap(Direction(azimuth + offsets[s], 0.0))) return false;
                double w = weights[s];
                for (int i = 0; i < _real; i++)
                    row[i] = Hypot(row[i], _vbapOut[i] * w);
            }
            double normSq = 0.0;
            for (int i = 0; i < _real; i++) normSq += row[i] * row[i];
            double norm = Math.Sqrt(normSq);
            if (norm <= 0.0) return false;
            double inv = 1.0 / norm;
            for (int i = 0; i < _real; i++) row[i] *= inv;
            return true;
        }

        private bool TryPan(double azimuth, double elevation, bool direct)
        {
            if (!_hasHull || !TryVbap(Direction(azimuth, elevation))) return false;
            for (int i = 0; i < _pointCount; i++)
                _vbapOut[i] = _vbapOut[i] > 0.0 ? Math.Sqrt(_vbapOut[i]) : 0.0;

            for (int k = 0; k < _pointCount - _real; k++)
            {
                int pt = _real + k;
                double v = _vbapOut[pt];
                if (v == 0.0) continue;
                if (direct)
                {
                    int target = _under[pt];
                    _vbapOut[target] = Hypot(_vbapOut[target], v);
                }
                else
                {
                    int fBase = pt * MaxReal;
                    for (int r = 0; r < _real; r++)
                        _vbapOut[r] = Hypot(_vbapOut[r], v * _fold[fBase + r]);
                }
            }

            double normSq = 0.0;
            for (int r = 0; r < _real; r++)
            {
                double g = _vbapOut[r];
                _panOut[r] = g;
                normSq += g * g;
            }
            double norm = Math.Sqrt(normSq);
            if (norm <= 0.0) return false;
            double inv = 1.0 / norm;
            for (int r = 0; r < _real; r++)
            {
                double g = _panOut[r] * inv;
                _panOut[r] = g < 0.0 ? 0.0 : (g > 1.0 ? 1.0 : g);
            }
            return true;
        }

        private void EnsureHull(ReadOnlySpan<byte> speakers)
        {
            bool same = speakers.Length == _layoutCount;
            if (same)
            {
                for (int i = 0; i < speakers.Length; i++)
                    if (_layout[i] != speakers[i]) { same = false; break; }
            }
            if (same) return;
            _layoutCount = speakers.Length <= MaxReal ? speakers.Length : MaxReal;
            for (int i = 0; i < _layoutCount; i++) _layout[i] = speakers[i];
            BuildHull(speakers);
            Reset();
        }

        /// <summary>
        /// Standalone 7.1 reference-column panning helper (useful for offline unit tests and verification).
        /// </summary>
        public bool TryPanReferenceLayout(ReadOnlySpan<byte> refSpeakers, double azimuthDeg, double elevationDeg, bool direct, Span<double> outColumns)
        {
            EnsureHull(refSpeakers);
            outColumns.Clear();
            if (!_hasHull || !TryPan(azimuthDeg, elevationDeg, direct)) return false;
            for (int r = 0; r < _real; r++)
            {
                int col = _columns[r];
                if (col < outColumns.Length) outColumns[col] = _panOut[r];
            }
            return true;
        }

        /// <summary>
        /// Fills every rendered mode-0 object fold into <paramref name="plan"/> with smooth per-frame ramping.
        /// Zero heap allocations in steady state.
        /// </summary>
        public unsafe void Apply(FoldPlan plan, XMetadata metadata, int frameLength)
        {
            if (!plan.HasUnknown || frameLength <= 0) return;
            var speakers = metadata.ReferenceSpeakers.AsSpan(0, metadata.ReferenceCount);
            EnsureHull(speakers);
            if (!_hasHull) return;

            int count = plan.SourceCount < XMetadata.MaxSources ? plan.SourceCount : XMetadata.MaxSources;
            for (int feed = 0; feed < count; feed++)
            {
                if (plan.SourceIsKnown(feed) || !metadata.FoldIsRendered(feed)) continue;
                ref SourceMetadata src = ref metadata.Sources[feed];
                if (!src.Present || !src.IsObject) continue;

                double az = src.Position.AzimuthDegrees;
                double el = src.Position.ElevationDegrees;
                bool direct = metadata.FoldIsDirect(feed);
                ref CachedRender prev = ref _rendered[feed];

                for (int c = 0; c < MaxReal; c++) _targetScratch[c] = 0f;

                if (prev.Valid && prev.Azimuth == az && prev.Elevation == el && prev.Direct == direct)
                {
                    for (int c = 0; c < MaxReal; c++) _targetScratch[c] = prev.Gains[c];
                }
                else
                {
                    if (!TryPan(az, el, direct)) continue;
                    for (int r = 0; r < _real; r++)
                        _targetScratch[_columns[r]] = (float)_panOut[r];
                }

                ushort bit = (ushort)(1 << feed);
                bool hasStart = prev.Valid && (_primed & bit) != 0;
                for (int c = 0; c < MaxReal; c++)
                    _startScratch[c] = hasStart ? prev.Gains[c] : _targetScratch[c];

                for (int col = 0; col < speakers.Length; col++)
                    plan.SetRamp(speakers[col], feed, _startScratch[col], _targetScratch[col], frameLength);

                plan.MarkKnown(feed);
                prev.Valid = true;
                prev.Azimuth = az;
                prev.Elevation = el;
                prev.Direct = direct;
                for (int c = 0; c < MaxReal; c++) prev.Gains[c] = _targetScratch[c];
                _primed |= bit;
            }
        }
    }
}
