using System;
using System.Collections.Generic;
using UnityEngine;

namespace RLSwarm.Arena
{
    /// <summary>
    /// Exact 2D polygon geometry, ear-clipping triangulation, world-scale PBR building extrusion,
    /// and curved road / viaduct / railway ribbon meshing utilities for real OpenStreetMap districts.
    /// </summary>
    public static class OsmPolygonUtils
    {
        public const float FacadeTileWidthMeters = 18.0f;  // 6 bays x 3.0m
        public const float FacadeTileHeightMeters = 14.0f; // 4 floors x 3.5m
        public const float RoofTileMeters = 12.0f;
        public const float OrthoSpanMeters = 760.0f;       // [-380m .. +380m] exact Esri satellite orthophoto span (550m arena + 740m skyline)

        public class MeshBuilder
        {
            public readonly List<Vector3> verts = new List<Vector3>(2048);
            public readonly List<Vector3> norms = new List<Vector3>(2048);
            public readonly List<Vector2> uvs = new List<Vector2>(2048);
            public readonly List<int> submesh0 = new List<int>(4096);
            public readonly List<int> submesh1 = new List<int>(2048);

            public bool HasGeometry => verts.Count > 0 && (submesh0.Count > 0 || submesh1.Count > 0);

            public Mesh ToMesh(string name, bool twoSubmeshes, bool calculateTangents)
            {
                var mesh = new Mesh { name = name };
                mesh.indexFormat = verts.Count > 60000
                    ? UnityEngine.Rendering.IndexFormat.UInt32
                    : UnityEngine.Rendering.IndexFormat.UInt16;
                mesh.SetVertices(verts);
                mesh.SetNormals(norms);
                mesh.SetUVs(0, uvs);

                if (twoSubmeshes)
                {
                    mesh.subMeshCount = 2;
                    mesh.SetTriangles(submesh0, 0);
                    mesh.SetTriangles(submesh1, 1);
                }
                else
                {
                    mesh.subMeshCount = 1;
                    mesh.SetTriangles(submesh0, 0);
                }

                if (calculateTangents && verts.Count > 0)
                {
                    mesh.RecalculateTangents();
                }
                mesh.RecalculateBounds();
                return mesh;
            }
        }

        public static float SignedArea2D(IReadOnlyList<Vector2> poly)
        {
            float sum = 0f;
            int n = poly.Count;
            for (int i = 0; i < n; i++)
            {
                Vector2 a = poly[i];
                Vector2 b = poly[(i + 1) % n];
                sum += a.x * b.y - b.x * a.y;
            }
            return 0.5f * sum;
        }

        public static Vector2[] EnsureCCW(List<OsmPoint2D> raw)
        {
            if (raw == null || raw.Count < 3) return null;
            var pts = new List<Vector2>(raw.Count);
            for (int i = 0; i < raw.Count; i++)
            {
                Vector2 p = new Vector2(raw[i].x, raw[i].z);
                if (pts.Count == 0 || (p - pts[pts.Count - 1]).sqrMagnitude > 0.25f)
                {
                    pts.Add(p);
                }
            }
            while (pts.Count >= 3 && (pts[0] - pts[pts.Count - 1]).sqrMagnitude <= 0.25f)
            {
                pts.RemoveAt(pts.Count - 1);
            }
            if (pts.Count < 3) return null;

            // Remove near-collinear & sharp hairline-spike vertices that ruin extrusion UVs and parapets
            bool changed = true;
            int pass = 0;
            while (changed && pts.Count > 3 && pass++ < 4)
            {
                changed = false;
                for (int i = 0; i < pts.Count && pts.Count > 3; i++)
                {
                    Vector2 prev = pts[(i - 1 + pts.Count) % pts.Count];
                    Vector2 cur = pts[i];
                    Vector2 next = pts[(i + 1) % pts.Count];
                    Vector2 d0 = cur - prev;
                    Vector2 d1 = next - cur;
                    float l0 = d0.magnitude;
                    float l1 = d1.magnitude;
                    if (l0 < 0.45f || l1 < 0.45f)
                    {
                        pts.RemoveAt(i);
                        changed = true;
                        break;
                    }
                    float dot = Vector2.Dot(d0 / l0, d1 / l1);
                    // Remove redundant straight-wall vertex (>175 deg) or razor-sharp 180-deg foldback spike
                    if (dot > 0.996f || dot < -0.975f)
                    {
                        pts.RemoveAt(i);
                        changed = true;
                        break;
                    }
                }
            }
            if (pts.Count < 3) return null;

            Vector2[] arr = pts.ToArray();
            float area = SignedArea2D(arr);
            if (Mathf.Abs(area) < 10.0f) return null;
            if (area < 0f) System.Array.Reverse(arr);
            return arr;
        }

        /// <summary>
        /// Cleans a road/railway polyline: drops micro-jags (< 0.9m) and gently bevels sharp corners
        /// so mitered asphalt ribbons, curbs, and elevated viaducts never pinch or self-fold.
        /// </summary>
        public static List<Vector2> SanitizePolyline2D(List<OsmPoint2D> raw, float minStep = 0.9f, float bevelDist = 2.2f)
        {
            var cleaned = new List<Vector2>();
            if (raw == null || raw.Count < 2) return cleaned;

            for (int i = 0; i < raw.Count; i++)
            {
                Vector2 p = raw[i].ToVector2();
                if (cleaned.Count == 0 || (p - cleaned[cleaned.Count - 1]).sqrMagnitude >= minStep * minStep)
                {
                    cleaned.Add(p);
                }
            }
            if (cleaned.Count < 2) return cleaned;

            // Bevel sharp turns (< ~110 deg) into clean 2-point curves so road & bridge miters stay razor-clean
            var smooth = new List<Vector2>(cleaned.Count + 8) { cleaned[0] };
            for (int i = 1; i < cleaned.Count - 1; i++)
            {
                Vector2 a = cleaned[i - 1];
                Vector2 b = cleaned[i];
                Vector2 c = cleaned[i + 1];
                Vector2 d0 = b - a;
                Vector2 d1 = c - b;
                float l0 = d0.magnitude;
                float l1 = d1.magnitude;
                if (l0 < 0.2f || l1 < 0.2f) continue;

                float dot = Vector2.Dot(d0 / l0, d1 / l1);
                if (dot < 0.45f && l0 > 2.0f && l1 > 2.0f)
                {
                    float cut = Mathf.Min(bevelDist, l0 * 0.35f, l1 * 0.35f);
                    smooth.Add(b - (d0 / l0) * cut);
                    smooth.Add(b + (d1 / l1) * cut);
                }
                else
                {
                    smooth.Add(b);
                }
            }
            smooth.Add(cleaned[cleaned.Count - 1]);
            return smooth;
        }

        /// <summary>
        /// Safely insets a CCW polygon inward by insetMeters using clamped miter bisectors.
        /// Returns null if the polygon is too narrow or any edge inverts.
        /// </summary>
        public static Vector2[] TryInsetPolygonCCW(Vector2[] ccwPoly, float insetMeters)
        {
            if (ccwPoly == null || ccwPoly.Length < 3 || insetMeters <= 0.001f) return null;
            int n = ccwPoly.Length;
            var inset = new Vector2[n];

            for (int i = 0; i < n; i++)
            {
                Vector2 prev = ccwPoly[(i - 1 + n) % n];
                Vector2 cur = ccwPoly[i];
                Vector2 next = ccwPoly[(i + 1) % n];

                Vector2 e0 = (cur - prev);
                Vector2 e1 = (next - cur);
                if (e0.sqrMagnitude < 1e-6f || e1.sqrMagnitude < 1e-6f) return null;
                e0.Normalize();
                e1.Normalize();

                // For CCW 2D polygon, inward normal of edge (dx, dz) is (-dz, dx)
                Vector2 in0 = new Vector2(-e0.y, e0.x);
                Vector2 in1 = new Vector2(-e1.y, e1.x);
                Vector2 bisector = in0 + in1;
                if (bisector.sqrMagnitude < 1e-4f)
                {
                    inset[i] = cur + in0 * insetMeters;
                }
                else
                {
                    bisector.Normalize();
                    float denom = Mathf.Max(0.55f, Vector2.Dot(bisector, in0));
                    float scale = Mathf.Min(1.75f, 1f / denom);
                    inset[i] = cur + bisector * (insetMeters * scale);
                }
            }

            if (SignedArea2D(inset) < 4.0f) return null;

            // Reject if any edge reversed direction (prevents bowtie/self-crossing inset rings)
            for (int i = 0; i < n; i++)
            {
                Vector2 origEdge = ccwPoly[(i + 1) % n] - ccwPoly[i];
                Vector2 newEdge = inset[(i + 1) % n] - inset[i];
                if (Vector2.Dot(origEdge, newEdge) <= 0.05f) return null;
            }
            return inset;
        }

        public static bool PointInPolygon2D(float px, float pz, Vector2[] poly)
        {
            if (poly == null || poly.Length < 3) return false;
            bool inside = false;
            int n = poly.Length;
            int j = n - 1;
            for (int i = 0; i < n; i++)
            {
                float xi = poly[i].x, zi = poly[i].y;
                float xj = poly[j].x, zj = poly[j].y;
                if (((zi > pz) != (zj > pz)) &&
                    (px < (xj - xi) * (pz - zi) / ((zj - zi) + 1e-9f) + xi))
                {
                    inside = !inside;
                }
                j = i;
            }
            return inside;
        }

        public static float DistancePointToSegment2D(float px, float pz, float ax, float az, float bx, float bz)
        {
            float dx = bx - ax;
            float dz = bz - az;
            float l2 = dx * dx + dz * dz;
            if (l2 < 1e-8f) return Mathf.Sqrt((px - ax) * (px - ax) + (pz - az) * (pz - az));
            float t = Mathf.Clamp01(((px - ax) * dx + (pz - az) * dz) / l2);
            float cx = ax + t * dx;
            float cz = az + t * dz;
            return Mathf.Sqrt((px - cx) * (px - cx) + (pz - cz) * (pz - cz));
        }

        public static bool IsPointInsideOrNearPolygon(float px, float pz, Vector2[] poly, float margin)
        {
            if (PointInPolygon2D(px, pz, poly)) return true;
            if (margin <= 0f || poly == null) return false;

            int n = poly.Length;
            for (int i = 0; i < n; i++)
            {
                Vector2 a = poly[i];
                Vector2 b = poly[(i + 1) % n];
                if (DistancePointToSegment2D(px, pz, a.x, a.y, b.x, b.y) < margin)
                {
                    return true;
                }
            }
            return false;
        }

        public static float MinDistanceToPolygonEdges2D(float px, float pz, Vector2[] poly)
        {
            if (poly == null || poly.Length < 2) return float.MaxValue;
            float best = float.MaxValue;
            int n = poly.Length;
            for (int i = 0; i < n; i++)
            {
                Vector2 a = poly[i];
                Vector2 b = poly[(i + 1) % n];
                float d = DistancePointToSegment2D(px, pz, a.x, a.y, b.x, b.y);
                if (d < best) best = d;
            }
            return best;
        }

        public static bool PointInBuilding2D(float px, float pz, Vector2[] outer, List<Vector2[]> holes)
        {
            if (!PointInPolygon2D(px, pz, outer)) return false;
            if (holes != null)
            {
                for (int i = 0; i < holes.Count; i++)
                {
                    if (PointInPolygon2D(px, pz, holes[i])) return false;
                }
            }
            return true;
        }

        public static bool PointInBuilding2D(float px, float pz, Vector2[] outer, OsmHolePolygonData[] holes)
        {
            if (!PointInPolygon2D(px, pz, outer)) return false;
            if (holes != null)
            {
                for (int i = 0; i < holes.Length; i++)
                {
                    if (PointInPolygon2D(px, pz, holes[i].polygon)) return false;
                }
            }
            return true;
        }

        /// <summary>
        /// True when (px, pz) lies inside the solid building structure or within margin of any outer or inner courtyard wall.
        /// Points strictly inside an open courtyard hole with >= margin wall clearance return false (navigable open air).
        /// </summary>
        public static bool IsPointInsideOrNearBuilding(float px, float pz, Vector2[] outer, OsmHolePolygonData[] holes, float margin)
        {
            if (!IsPointInsideOrNearPolygon(px, pz, outer, margin)) return false;
            if (holes != null && holes.Length > 0)
            {
                for (int i = 0; i < holes.Length; i++)
                {
                    Vector2[] hole = holes[i].polygon;
                    if (hole == null || hole.Length < 3) continue;
                    if (PointInPolygon2D(px, pz, hole))
                    {
                        return margin > 0f && MinDistanceToPolygonEdges2D(px, pz, hole) < margin;
                    }
                }
            }
            return true;
        }

        /// <summary>
        /// True when (px, pz) sits on the solid roof deck at least edgeMargin meters from both outer and courtyard walls.
        /// </summary>
        public static bool IsPointOnSolidRoofWithMargin(
            float px,
            float pz,
            Vector2[] outer,
            List<Vector2[]> holes,
            float edgeMargin)
        {
            if (!PointInBuilding2D(px, pz, outer, holes)) return false;
            if (edgeMargin <= 0f) return true;
            if (MinDistanceToPolygonEdges2D(px, pz, outer) < edgeMargin) return false;
            if (holes != null)
            {
                for (int h = 0; h < holes.Count; h++)
                {
                    if (MinDistanceToPolygonEdges2D(px, pz, holes[h]) < edgeMargin) return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Finds a valid point on the solid roof deck (never floating above an open courtyard hole).
        /// </summary>
        public static bool TryFindSolidRoofPoint(
            Vector2[] outer,
            List<Vector2[]> holes,
            Vector2 preferred,
            float edgeMargin,
            out Vector2 solidPoint)
        {
            bool IsGood(Vector2 p) => IsPointOnSolidRoofWithMargin(p.x, p.y, outer, holes, edgeMargin);

            if (IsGood(preferred))
            {
                solidPoint = preferred;
                return true;
            }

            if (outer != null && outer.Length >= 3)
            {
                int n = outer.Length;
                float probeDist = Mathf.Max(2.5f, edgeMargin + 1.8f);
                for (int i = 0; i < n; i++)
                {
                    Vector2 a = outer[i];
                    Vector2 b = outer[(i + 1) % n];
                    Vector2 edge = b - a;
                    float len = edge.magnitude;
                    if (len < 4.0f) continue;
                    Vector2 inward = new Vector2(-edge.y / len, edge.x / len);
                    Vector2 mid = (a + b) * 0.5f;
                    Vector2 cand = mid + inward * probeDist;
                    if (IsGood(cand))
                    {
                        solidPoint = cand;
                        return true;
                    }
                }
            }

            solidPoint = preferred;
            return false;
        }

        private static bool IsPointInReflexOrConvexSector(Vector2 prev, Vector2 cur, Vector2 next, Vector2 target)
        {
            Vector2 dPrev = prev - cur;
            Vector2 dNext = next - cur;
            Vector2 dTgt = target - cur;
            // In a CCW polygon, interior is strictly to the LEFT of (prev->cur) and (cur->next).
            // Vertex cur is convex iff Cross2D(cur - prev, next - cur) >= 0 <=> Cross2D(dNext, dPrev) >= 0.
            bool isConvex = Cross2D(cur - prev, next - cur) >= -1e-6f;
            if (isConvex)
            {
                return Cross2D(dNext, dTgt) >= -1e-6f && Cross2D(dTgt, dPrev) >= -1e-6f;
            }
            return !(Cross2D(dPrev, dTgt) > 1e-6f && Cross2D(dTgt, dNext) > 1e-6f);
        }

        /// <summary>
        /// Merges one or more CCW courtyard holes into a CCW outer polygon using Eberly's mutually-visible
        /// bridge-cut algorithm so ear-clipping triangulates true hollow rooftops with zero triangles crossing courtyards.
        /// </summary>
        public static Vector2[] MergeHolesIntoSimpleCCW(Vector2[] outerCCW, List<Vector2[]> holesCCW)
        {
            if (outerCCW == null || outerCCW.Length < 3) return outerCCW;
            if (holesCCW == null || holesCCW.Count == 0) return outerCCW;

            float outerArea = Mathf.Abs(SignedArea2D(outerCCW));
            var validHoles = new List<(Vector2[] holeCW, int maxXIdx, float maxX)>();

            for (int h = 0; h < holesCCW.Count; h++)
            {
                Vector2[] hole = holesCCW[h];
                if (hole == null || hole.Length < 3) continue;
                float holeArea = Mathf.Abs(SignedArea2D(hole));
                if (holeArea < 4.0f || holeArea >= outerArea * 0.92f) continue;

                // Verify hole centroid lies inside outer polygon
                Vector2 hc = Vector2.zero;
                for (int k = 0; k < hole.Length; k++) hc += hole[k];
                hc /= hole.Length;
                if (!PointInPolygon2D(hc.x, hc.y, outerCCW)) continue;

                // Convert hole to CW for interior boundary orientation
                int hn = hole.Length;
                var holeCW = new Vector2[hn];
                for (int k = 0; k < hn; k++) holeCW[k] = hole[hn - 1 - k];

                int mIdx = 0;
                for (int k = 1; k < hn; k++)
                {
                    if (holeCW[k].x > holeCW[mIdx].x ||
                        (Mathf.Abs(holeCW[k].x - holeCW[mIdx].x) < 1e-5f && holeCW[k].y > holeCW[mIdx].y))
                    {
                        mIdx = k;
                    }
                }
                validHoles.Add((holeCW, mIdx, holeCW[mIdx].x));
            }

            if (validHoles.Count == 0) return outerCCW;

            // Sort holes by rightmost X descending so earlier cuts never obstruct later +X rays
            validHoles.Sort((a, b) => b.maxX.CompareTo(a.maxX));

            var poly = new List<Vector2>(outerCCW);

            for (int h = 0; h < validHoles.Count; h++)
            {
                Vector2[] holeCW = validHoles[h].holeCW;
                int mIdx = validHoles[h].maxXIdx;
                Vector2 M = holeCW[mIdx];

                int m = poly.Count;
                float bestIx = float.MaxValue;
                int pIdx = -1;
                bool bestIsVertex = false;
                Vector2 bestI = Vector2.zero;
                Vector2 P = Vector2.zero;

                for (int i = 0; i < m; i++)
                {
                    int next = (i + 1) % m;
                    Vector2 A = poly[i];
                    Vector2 B = poly[next];

                    // Direct +X ray hit on vertex A
                    if (Mathf.Abs(A.y - M.y) < 1e-5f && A.x >= M.x - 1e-5f && A.x < bestIx - 1e-5f)
                    {
                        Vector2 prev = poly[(i - 1 + m) % m];
                        if (IsPointInReflexOrConvexSector(prev, A, B, M))
                        {
                            bestIx = A.x;
                            bestI = A;
                            P = A;
                            pIdx = i;
                            bestIsVertex = true;
                        }
                        continue;
                    }

                    // Upward boundary edge (interior is to the left of A->B, so +X ray hits from interior)
                    if (A.y <= M.y && B.y >= M.y && B.y > A.y + 1e-6f)
                    {
                        float t = (M.y - A.y) / (B.y - A.y);
                        float ix = A.x + t * (B.x - A.x);
                        if (ix >= M.x - 1e-5f && ix < bestIx - 1e-5f)
                        {
                            bestIx = ix;
                            bestI = new Vector2(ix, M.y);
                            if (A.x >= B.x) { P = A; pIdx = i; }
                            else { P = B; pIdx = next; }
                            bestIsVertex = false;
                        }
                    }
                }

                if (pIdx < 0)
                {
                    // Fallback: pick closest visible vertex to the right (or globally closest)
                    float bestD2 = float.MaxValue;
                    for (int i = 0; i < m; i++)
                    {
                        float d2 = (poly[i] - M).sqrMagnitude;
                        if (d2 < bestD2) { bestD2 = d2; pIdx = i; P = poly[i]; }
                    }
                    bestIsVertex = true;
                }

                if (!bestIsVertex)
                {
                    // Check if any polygon vertex R lies inside triangle (M, bestI, P); choose minimum angle to +X
                    float bestSlope = float.MaxValue;
                    float bestDist2 = float.MaxValue;
                    int reflexIdx = -1;

                    for (int k = 0; k < m; k++)
                    {
                        if (k == pIdx) continue;
                        Vector2 R = poly[k];
                        if ((R - P).sqrMagnitude < 1e-8f || (R - M).sqrMagnitude < 1e-8f) continue;
                        if (R.x < M.x - 1e-5f) continue;

                        if (PointInTriangle2D(R, M, bestI, P) || PointInTriangle2D(R, M, P, bestI))
                        {
                            float dx = Mathf.Max(1e-6f, R.x - M.x);
                            float slope = Mathf.Abs(R.y - M.y) / dx;
                            float d2 = (R - M).sqrMagnitude;
                            if (slope < bestSlope - 1e-5f || (Mathf.Abs(slope - bestSlope) <= 1e-5f && d2 < bestDist2))
                            {
                                bestSlope = slope;
                                bestDist2 = d2;
                                reflexIdx = k;
                            }
                        }
                    }

                    if (reflexIdx >= 0)
                    {
                        pIdx = reflexIdx;
                        P = poly[pIdx];
                    }
                }

                // If previous bridge cuts duplicated coordinate P, pick the copy whose interior sector sees M
                int bridgeIdx = pIdx;
                for (int k = 0; k < m; k++)
                {
                    if ((poly[k] - P).sqrMagnitude > 1e-8f) continue;
                    Vector2 prev = poly[(k - 1 + m) % m];
                    Vector2 next = poly[(k + 1) % m];
                    if (IsPointInReflexOrConvexSector(prev, poly[k], next, M))
                    {
                        bridgeIdx = k;
                        break;
                    }
                }

                // Splice bridge: ... -> poly[bridgeIdx] -> M -> holeCW... -> M -> poly[bridgeIdx] -> ...
                int hn = holeCW.Length;
                var splice = new List<Vector2>(hn + 2);
                for (int k = 0; k < hn; k++)
                {
                    splice.Add(holeCW[(mIdx + k) % hn]);
                }
                splice.Add(M);
                splice.Add(poly[bridgeIdx]);
                poly.InsertRange(bridgeIdx + 1, splice);
            }

            return poly.ToArray();
        }

        /// <summary>
        /// Robust ear-clipping triangulation of a simple CCW 2D polygon (including bridge-merged multi-hole polygons).
        /// Returns index triples (a, b, c) in CCW 2D order.
        /// </summary>
        public static List<int> TriangulateCCW(Vector2[] poly)
        {
            var tris = new List<int>();
            if (poly == null || poly.Length < 3) return tris;

            var indices = new List<int>(poly.Length);
            for (int i = 0; i < poly.Length; i++) indices.Add(i);

            int guard = poly.Length * poly.Length + 64;
            while (indices.Count > 3 && guard-- > 0)
            {
                bool earFound = false;
                int m = indices.Count;
                for (int i = 0; i < m; i++)
                {
                    int iPrev = indices[(i - 1 + m) % m];
                    int iCurr = indices[i];
                    int iNext = indices[(i + 1) % m];

                    Vector2 a = poly[iPrev];
                    Vector2 b = poly[iCurr];
                    Vector2 c = poly[iNext];

                    if (Cross2D(b - a, c - a) <= 1e-5f) continue; // Reflex or collinear vertex

                    bool containsOther = false;
                    for (int k = 0; k < m; k++)
                    {
                        int idx = indices[k];
                        if (idx == iPrev || idx == iCurr || idx == iNext) continue;
                        Vector2 pk = poly[idx];
                        // Ignore coincident duplicate vertices produced by hole-bridge seams
                        if ((pk - a).sqrMagnitude < 1e-8f || (pk - b).sqrMagnitude < 1e-8f || (pk - c).sqrMagnitude < 1e-8f)
                            continue;
                        if (PointInTriangle2D(pk, a, b, c))
                        {
                            containsOther = true;
                            break;
                        }
                    }

                    if (!containsOther)
                    {
                        tris.Add(iPrev);
                        tris.Add(iCurr);
                        tris.Add(iNext);
                        indices.RemoveAt(i);
                        earFound = true;
                        break;
                    }
                }

                if (!earFound)
                {
                    // Degenerate fallback: clip least-reflex corner so no polygon is ever silently lost
                    int bestIdx = 0;
                    float bestCross = -1e9f;
                    int m2 = indices.Count;
                    for (int i = 0; i < m2; i++)
                    {
                        float cr = Cross2D(
                            poly[indices[i]] - poly[indices[(i - 1 + m2) % m2]],
                            poly[indices[(i + 1) % m2]] - poly[indices[(i - 1 + m2) % m2]]);
                        if (cr > bestCross)
                        {
                            bestCross = cr;
                            bestIdx = i;
                        }
                    }
                    int iPrev = indices[(bestIdx - 1 + m2) % m2];
                    int iCurr = indices[bestIdx];
                    int iNext = indices[(bestIdx + 1) % m2];
                    tris.Add(iPrev);
                    tris.Add(iCurr);
                    tris.Add(iNext);
                    indices.RemoveAt(bestIdx);
                }
            }

            if (indices.Count == 3)
            {
                tris.Add(indices[0]);
                tris.Add(indices[1]);
                tris.Add(indices[2]);
            }

            return tris;
        }

        /// <summary>
        /// Extrudes a real CCW building footprint polygon (with optional CCW courtyard holes) into:
        /// - Submesh 0: vertical photographic PBR facade walls (outer + inner courtyard walls)
        /// - Submesh 1: true hollow rooftop cap facing +Y
        /// - optionalParapetBuilder: mitered 3D concrete parapet loops along outer roofline and courtyard rims
        /// </summary>
        public static void AppendExtrudedBuilding(
            MeshBuilder target,
            Vector2[] ccwPoly,
            float height,
            float baseY = 0f,
            MeshBuilder optionalColliderBuilder = null,
            MeshBuilder optionalParapetBuilder = null,
            bool useOrthoRoofUVs = false,
            List<Vector2[]> holesCCW = null)
        {
            if (ccwPoly == null || ccwPoly.Length < 3 || height <= 0.5f) return;

            float topY = baseY + height;
            // Quantize vertical UVs to whole architectural floors (4 floors per tile -> 0.25 per floor) so windows are never cut horizontally
            int floors = Mathf.Max(1, Mathf.RoundToInt(height / 3.5f));
            float vTop = floors * 0.25f;
            int n = ccwPoly.Length;

            // 1. Outer vertical facade walls with bay-quantized UVs (zero half-sliced windows at building corners!)
            for (int i = 0; i < n; i++)
            {
                Vector2 p0 = ccwPoly[i];
                Vector2 p1 = ccwPoly[(i + 1) % n];
                float edgeLen = Vector2.Distance(p0, p1);
                if (edgeLen < 0.05f) continue;

                Vector3 outNorm = new Vector3(p1.y - p0.y, 0f, -(p1.x - p0.x)).normalized;

                // Map wide edges to exact whole 3.0m window bays (6 bays/tile); narrow corner notches map to solid masonry pilaster strip
                float uEnd = edgeLen >= 2.2f
                    ? Mathf.Max(1, Mathf.RoundToInt(edgeLen / 3.0f)) / 6.0f
                    : 0.028f;

                AppendWallQuad(target, p0, p1, baseY, topY, outNorm, uEnd, vTop, toSubmesh0: true);
                if (optionalColliderBuilder != null)
                {
                    AppendWallQuad(optionalColliderBuilder, p0, p1, baseY, topY, outNorm, uEnd, vTop, toSubmesh0: true);
                }
            }

            // 1b. Inner courtyard facade walls (hole reversed to CW so normals face inward into the open courtyard!)
            if (holesCCW != null && holesCCW.Count > 0)
            {
                for (int h = 0; h < holesCCW.Count; h++)
                {
                    Vector2[] hole = holesCCW[h];
                    if (hole == null || hole.Length < 3) continue;
                    int hn = hole.Length;
                    for (int i = 0; i < hn; i++)
                    {
                        // Reverse winding: p0 = hole[(i+1)%hn], p1 = hole[i] -> CW edge
                        Vector2 p0 = hole[(i + 1) % hn];
                        Vector2 p1 = hole[i];
                        float edgeLen = Vector2.Distance(p0, p1);
                        if (edgeLen < 0.05f) continue;

                        Vector3 courtNorm = new Vector3(p1.y - p0.y, 0f, -(p1.x - p0.x)).normalized;
                        float uEnd = edgeLen >= 2.2f
                            ? Mathf.Max(1, Mathf.RoundToInt(edgeLen / 3.0f)) / 6.0f
                            : 0.028f;

                        AppendWallQuad(target, p0, p1, baseY, topY, courtNorm, uEnd, vTop, toSubmesh0: true);
                        if (optionalColliderBuilder != null)
                        {
                            AppendWallQuad(optionalColliderBuilder, p0, p1, baseY, topY, courtNorm, uEnd, vTop, toSubmesh0: true);
                        }
                    }

                    if (optionalParapetBuilder != null && height >= 6.5f)
                    {
                        AppendMiteredHoleParapetLoop(optionalParapetBuilder, hole, ccwPoly, topY, parapetWidth: 0.42f, parapetHeight: 0.72f);
                    }
                }
            }

            // 2. Clean watertight mitered closed-loop outer rooftop parapet wall (zero corner spikes or z-fighting!)
            if (optionalParapetBuilder != null && height >= 6.5f)
            {
                AppendMiteredParapetLoop(optionalParapetBuilder, ccwPoly, topY, parapetWidth: 0.48f, parapetHeight: 0.78f);
            }

            // 3. Clean architectural rooftop surface facing +Y (hollowed around courtyard holes!)
            Vector2[] roofPoly = (holesCCW != null && holesCCW.Count > 0)
                ? MergeHolesIntoSimpleCCW(ccwPoly, holesCCW)
                : ccwPoly;

            List<int> roofTris = TriangulateCCW(roofPoly);
            if (roofTris.Count >= 3)
            {
                if (useOrthoRoofUVs)
                {
                    AppendFlatCapOrtho(target, roofPoly, roofTris, topY, faceUp: true, useSubmesh1: true);
                }
                else
                {
                    AppendFlatCap(target, roofPoly, roofTris, topY, faceUp: true, RoofTileMeters, useSubmesh1: true);
                }

                if (optionalColliderBuilder != null)
                {
                    AppendFlatCap(optionalColliderBuilder, roofPoly, roofTris, topY, faceUp: true, RoofTileMeters, useSubmesh1: false);
                }
            }
        }

        /// <summary>
        /// Builds a continuous, watertight mitered rooftop concrete coping & parapet loop flush with the facade.
        /// Eliminates protruding un-mitered corner spikes and overlapping vertex z-fighting completely.
        /// </summary>
        public static void AppendMiteredParapetLoop(
            MeshBuilder target,
            Vector2[] ccwPoly,
            float roofY,
            float parapetWidth = 0.48f,
            float parapetHeight = 0.78f)
        {
            if (target == null || ccwPoly == null || ccwPoly.Length < 3) return;
            Vector2[] inner = TryInsetPolygonCCW(ccwPoly, parapetWidth);
            if (inner == null) return;

            int n = ccwPoly.Length;
            float yBot = roofY - 0.04f;
            float yTop = roofY + parapetHeight;

            for (int i = 0; i < n; i++)
            {
                int next = (i + 1) % n;
                Vector2 o0 = ccwPoly[i];
                Vector2 o1 = ccwPoly[next];
                Vector2 i0 = inner[i];
                Vector2 i1 = inner[next];

                float outerLen = Vector2.Distance(o0, o1);
                float innerLen = Vector2.Distance(i0, i1);
                if (outerLen < 0.05f) continue;

                // Outer face (flush with facade)
                Vector3 outN = new Vector3(o1.y - o0.y, 0f, -(o1.x - o0.x)).normalized;
                AppendWallQuad(target, o0, o1, yBot, yTop, outN, outerLen / 4f, parapetHeight / 4f, toSubmesh0: true);

                // Inner face (facing inward across rooftop)
                if (innerLen > 0.05f)
                {
                    Vector3 inN = new Vector3(-(i1.y - i0.y), 0f, i1.x - i0.x).normalized;
                    AppendWallQuad(target, i1, i0, roofY, yTop, inN, innerLen / 4f, parapetHeight / 4f, toSubmesh0: true);
                }

                // Top coping cap quad: (o0, o1, i1, i0) facing +Y (CW from above: o0 -> i0 -> i1 & o0 -> i1 -> o1)
                int b = target.verts.Count;
                target.verts.Add(new Vector3(o0.x, yTop, o0.y));
                target.verts.Add(new Vector3(i0.x, yTop, i0.y));
                target.verts.Add(new Vector3(i1.x, yTop, i1.y));
                target.verts.Add(new Vector3(o1.x, yTop, o1.y));
                for (int k = 0; k < 4; k++) target.norms.Add(Vector3.up);
                target.uvs.Add(new Vector2(o0.x * 0.25f, o0.y * 0.25f));
                target.uvs.Add(new Vector2(i0.x * 0.25f, i0.y * 0.25f));
                target.uvs.Add(new Vector2(i1.x * 0.25f, i1.y * 0.25f));
                target.uvs.Add(new Vector2(o1.x * 0.25f, o1.y * 0.25f));

                target.submesh0.Add(b); target.submesh0.Add(b + 1); target.submesh0.Add(b + 2);
                target.submesh0.Add(b); target.submesh0.Add(b + 2); target.submesh0.Add(b + 3);
            }
        }

        /// <summary>
        /// Offsets a CCW courtyard hole outward onto the surrounding roof deck by outsetMeters, returning null if invalid.
        /// </summary>
        public static Vector2[] TryOutsetHoleOnRoofCCW(Vector2[] holeCCW, Vector2[] outerCCW, float outsetMeters)
        {
            if (holeCCW == null || holeCCW.Length < 3 || outsetMeters <= 0.01f) return null;
            int n = holeCCW.Length;
            var outset = new Vector2[n];

            for (int i = 0; i < n; i++)
            {
                Vector2 prev = holeCCW[(i - 1 + n) % n];
                Vector2 cur = holeCCW[i];
                Vector2 next = holeCCW[(i + 1) % n];

                Vector2 e0 = cur - prev;
                Vector2 e1 = next - cur;
                if (e0.sqrMagnitude < 1e-6f || e1.sqrMagnitude < 1e-6f) return null;
                e0.Normalize();
                e1.Normalize();

                // Outward normal of CCW hole edge (dx, dz) onto the roof deck is (dz, -dx)
                Vector2 out0 = new Vector2(e0.y, -e0.x);
                Vector2 out1 = new Vector2(e1.y, -e1.x);
                Vector2 bisector = out0 + out1;
                if (bisector.sqrMagnitude < 1e-4f)
                {
                    outset[i] = cur + out0 * outsetMeters;
                }
                else
                {
                    bisector.Normalize();
                    float denom = Mathf.Max(0.55f, Vector2.Dot(bisector, out0));
                    float scale = Mathf.Min(1.65f, 1f / denom);
                    outset[i] = cur + bisector * (outsetMeters * scale);
                }

                // Never poke through thin outer building walls
                if (outerCCW != null && !PointInPolygon2D(outset[i].x, outset[i].y, outerCCW)) return null;
            }

            for (int i = 0; i < n; i++)
            {
                Vector2 origEdge = holeCCW[(i + 1) % n] - holeCCW[i];
                Vector2 newEdge = outset[(i + 1) % n] - outset[i];
                if (Vector2.Dot(origEdge, newEdge) <= 0.05f) return null;
            }
            return outset;
        }

        /// <summary>
        /// Builds a clean watertight mitered parapet loop around an inner courtyard hole rim on the roof deck.
        /// </summary>
        public static void AppendMiteredHoleParapetLoop(
            MeshBuilder target,
            Vector2[] holeCCW,
            Vector2[] outerCCW,
            float roofY,
            float parapetWidth = 0.42f,
            float parapetHeight = 0.72f)
        {
            if (target == null || holeCCW == null || holeCCW.Length < 3) return;
            Vector2[] roofRing = TryOutsetHoleOnRoofCCW(holeCCW, outerCCW, parapetWidth);
            if (roofRing == null) return;

            int n = holeCCW.Length;
            float yBot = roofY - 0.04f;
            float yTop = roofY + parapetHeight;

            for (int i = 0; i < n; i++)
            {
                int next = (i + 1) % n;
                Vector2 h0 = holeCCW[i];
                Vector2 h1 = holeCCW[next];
                Vector2 r0 = roofRing[i];
                Vector2 r1 = roofRing[next];

                float holeLen = Vector2.Distance(h0, h1);
                float roofLen = Vector2.Distance(r0, r1);
                if (holeLen < 0.05f) continue;

                // Courtyard-facing vertical face (CW edge h1 -> h0 faces inward into courtyard)
                Vector3 courtN = new Vector3(h0.y - h1.y, 0f, -(h0.x - h1.x)).normalized;
                AppendWallQuad(target, h1, h0, yBot, yTop, courtN, holeLen / 4f, parapetHeight / 4f, toSubmesh0: true);

                // Roof-facing vertical face (CCW edge r0 -> r1 faces outward across roof deck)
                if (roofLen > 0.05f)
                {
                    Vector3 roofN = new Vector3(r1.y - r0.y, 0f, -(r1.x - r0.x)).normalized;
                    AppendWallQuad(target, r0, r1, roofY, yTop, roofN, roofLen / 4f, parapetHeight / 4f, toSubmesh0: true);
                }

                // Top coping cap quad: (r0, h0, h1, r1) facing +Y
                int b = target.verts.Count;
                target.verts.Add(new Vector3(r0.x, yTop, r0.y));
                target.verts.Add(new Vector3(h0.x, yTop, h0.y));
                target.verts.Add(new Vector3(h1.x, yTop, h1.y));
                target.verts.Add(new Vector3(r1.x, yTop, r1.y));
                for (int k = 0; k < 4; k++) target.norms.Add(Vector3.up);
                target.uvs.Add(new Vector2(r0.x * 0.25f, r0.y * 0.25f));
                target.uvs.Add(new Vector2(h0.x * 0.25f, h0.y * 0.25f));
                target.uvs.Add(new Vector2(h1.x * 0.25f, h1.y * 0.25f));
                target.uvs.Add(new Vector2(r1.x * 0.25f, r1.y * 0.25f));

                target.submesh0.Add(b); target.submesh0.Add(b + 1); target.submesh0.Add(b + 2);
                target.submesh0.Add(b); target.submesh0.Add(b + 2); target.submesh0.Add(b + 3);
            }
        }

        /// <summary>
        /// Subdivides a 2D polyline so no segment exceeds maxSegLen (smoothly conforms roads/rails to sloped DEM terrain).
        /// </summary>
        public static List<Vector2> SubdividePolyline2D(List<Vector2> pts, float maxSegLen = 8.0f)
        {
            if (pts == null || pts.Count < 2 || maxSegLen <= 0.5f) return pts;
            var result = new List<Vector2>(pts.Count * 2) { pts[0] };
            for (int i = 0; i < pts.Count - 1; i++)
            {
                Vector2 a = pts[i];
                Vector2 b = pts[i + 1];
                float len = Vector2.Distance(a, b);
                if (len > maxSegLen)
                {
                    int steps = Mathf.CeilToInt(len / maxSegLen);
                    for (int s = 1; s < steps; s++)
                    {
                        result.Add(Vector2.Lerp(a, b, s / (float)steps));
                    }
                }
                result.Add(b);
            }
            return result;
        }

        /// <summary>
        /// Subdivides long edges of a CCW 2D polygon so large parks and rivers hug sloped DEM terrain cleanly.
        /// </summary>
        public static Vector2[] SubdividePolygonEdges2D(Vector2[] poly, float maxEdgeLen = 12.0f)
        {
            if (poly == null || poly.Length < 3 || maxEdgeLen <= 1f) return poly;
            bool needsSplit = false;
            int n = poly.Length;
            for (int i = 0; i < n; i++)
            {
                if (Vector2.Distance(poly[i], poly[(i + 1) % n]) > maxEdgeLen) { needsSplit = true; break; }
            }
            if (!needsSplit) return poly;

            var outPts = new List<Vector2>(n * 2);
            for (int i = 0; i < n; i++)
            {
                Vector2 a = poly[i];
                Vector2 b = poly[(i + 1) % n];
                outPts.Add(a);
                float len = Vector2.Distance(a, b);
                if (len > maxEdgeLen)
                {
                    int steps = Mathf.Min(12, Mathf.CeilToInt(len / maxEdgeLen));
                    for (int s = 1; s < steps; s++)
                    {
                        outPts.Add(Vector2.Lerp(a, b, s / (float)steps));
                    }
                }
            }
            return outPts.ToArray();
        }

        /// <summary>
        /// Builds a smooth gridRes x gridRes 3D DEM terrain mesh (visual + optional physics collider)
        /// with central-difference smooth normals, world-scale tiled UVs, and a clean perimeter skirt down to y=-1.5m.
        /// </summary>
        public static void AppendTerrainGridMesh(
            MeshBuilder visualTarget,
            MeshBuilder colliderTarget,
            float spanMeters,
            int gridRes,
            Func<float, float, float> sampleGroundY,
            float uvTileMeters = 16f)
        {
            if (visualTarget == null && colliderTarget == null) return;
            int res = Mathf.Clamp(gridRes, 8, 96);
            float half = spanMeters * 0.5f;
            float cell = spanMeters / res;
            float invTile = 1f / Mathf.Max(0.5f, uvTileMeters);
            int stride = res + 1;

            var heights = new float[stride * stride];
            for (int iz = 0; iz <= res; iz++)
            {
                float z = -half + iz * cell;
                for (int ix = 0; ix <= res; ix++)
                {
                    float x = -half + ix * cell;
                    heights[iz * stride + ix] = sampleGroundY != null ? sampleGroundY(x, z) : 0f;
                }
            }

            void EmitInto(MeshBuilder dst, bool addPerimeterSkirt)
            {
                if (dst == null) return;
                int baseV = dst.verts.Count;
                for (int iz = 0; iz <= res; iz++)
                {
                    float z = -half + iz * cell;
                    int izPrev = Mathf.Max(0, iz - 1);
                    int izNext = Mathf.Min(res, iz + 1);
                    for (int ix = 0; ix <= res; ix++)
                    {
                        float x = -half + ix * cell;
                        int ixPrev = Mathf.Max(0, ix - 1);
                        int ixNext = Mathf.Min(res, ix + 1);
                        float h = heights[iz * stride + ix];

                        float dhdx = (heights[iz * stride + ixNext] - heights[iz * stride + ixPrev]) / (Mathf.Max(1, ixNext - ixPrev) * cell);
                        float dhdz = (heights[izNext * stride + ix] - heights[izPrev * stride + ix]) / (Mathf.Max(1, izNext - izPrev) * cell);
                        Vector3 nrm = new Vector3(-dhdx, 1f, -dhdz).normalized;

                        dst.verts.Add(new Vector3(x, h, z));
                        dst.norms.Add(nrm);
                        dst.uvs.Add(new Vector2(x * invTile, z * invTile));
                    }
                }

                for (int iz = 0; iz < res; iz++)
                {
                    for (int ix = 0; ix < res; ix++)
                    {
                        int v00 = baseV + iz * stride + ix;
                        int v10 = v00 + 1;
                        int v01 = v00 + stride;
                        int v11 = v01 + 1;
                        // Left-handed +Y upward winding
                        dst.submesh0.Add(v00); dst.submesh0.Add(v01); dst.submesh0.Add(v11);
                        dst.submesh0.Add(v00); dst.submesh0.Add(v11); dst.submesh0.Add(v10);
                    }
                }

                if (addPerimeterSkirt)
                {
                    const float skirtBottomY = -1.5f;
                    // South edge (iz=0, outward normal -Z), North edge (iz=res, +Z), West (ix=0, -X), East (ix=res, +X)
                    for (int ix = 0; ix < res; ix++)
                    {
                        float x0 = -half + ix * cell, x1 = x0 + cell;
                        AppendSlopedWallQuad(dst, new Vector2(x0, -half), new Vector2(x1, -half), skirtBottomY, heights[ix], skirtBottomY, heights[ix + 1], Vector3.back, cell * invTile, 1f);
                        AppendSlopedWallQuad(dst, new Vector2(x1, half), new Vector2(x0, half), skirtBottomY, heights[res * stride + ix + 1], skirtBottomY, heights[res * stride + ix], Vector3.forward, cell * invTile, 1f);
                    }
                    for (int iz = 0; iz < res; iz++)
                    {
                        float z0 = -half + iz * cell, z1 = z0 + cell;
                        AppendSlopedWallQuad(dst, new Vector2(-half, z1), new Vector2(-half, z0), skirtBottomY, heights[(iz + 1) * stride], skirtBottomY, heights[iz * stride], Vector3.left, cell * invTile, 1f);
                        AppendSlopedWallQuad(dst, new Vector2(half, z0), new Vector2(half, z1), skirtBottomY, heights[iz * stride + res], skirtBottomY, heights[(iz + 1) * stride + res], Vector3.right, cell * invTile, 1f);
                    }
                }
            }

            EmitInto(visualTarget, addPerimeterSkirt: true);
            EmitInto(colliderTarget, addPerimeterSkirt: false);
        }

        private static void AppendSlopedWallQuad(
            MeshBuilder target,
            Vector2 p0,
            Vector2 p1,
            float y0Bot,
            float y0Top,
            float y1Bot,
            float y1Top,
            Vector3 outNorm,
            float uEnd,
            float vTop)
        {
            int b = target.verts.Count;
            target.verts.Add(new Vector3(p0.x, y0Bot, p0.y));
            target.verts.Add(new Vector3(p0.x, y0Top, p0.y));
            target.verts.Add(new Vector3(p1.x, y1Top, p1.y));
            target.verts.Add(new Vector3(p1.x, y1Bot, p1.y));
            for (int k = 0; k < 4; k++) target.norms.Add(outNorm);
            target.uvs.Add(new Vector2(0f, 0f));
            target.uvs.Add(new Vector2(0f, vTop));
            target.uvs.Add(new Vector2(uEnd, vTop));
            target.uvs.Add(new Vector2(uEnd, 0f));
            target.submesh0.Add(b); target.submesh0.Add(b + 1); target.submesh0.Add(b + 2);
            target.submesh0.Add(b); target.submesh0.Add(b + 2); target.submesh0.Add(b + 3);
        }

        /// <summary>
        /// Appends a single exact 520m x 520m aerial satellite orthophoto ground mesh aligned sub-meter with OSM geometry.
        /// </summary>
        public static void AppendOrthophotoGroundMesh(MeshBuilder target, float spanMeters = OrthoSpanMeters, float y = 0.02f)
        {
            float h = spanMeters * 0.5f;
            int b = target.verts.Count;
            target.verts.Add(new Vector3(-h, y, -h)); // SW -> (0,0)
            target.verts.Add(new Vector3(-h, y, +h)); // NW -> (0,1)
            target.verts.Add(new Vector3(+h, y, +h)); // NE -> (1,1)
            target.verts.Add(new Vector3(+h, y, -h)); // SE -> (1,0)

            for (int i = 0; i < 4; i++) target.norms.Add(Vector3.up);
            target.uvs.Add(new Vector2(0f, 0f));
            target.uvs.Add(new Vector2(0f, 1f));
            target.uvs.Add(new Vector2(1f, 1f));
            target.uvs.Add(new Vector2(1f, 0f));

            target.submesh0.Add(b); target.submesh0.Add(b + 1); target.submesh0.Add(b + 2);
            target.submesh0.Add(b); target.submesh0.Add(b + 2); target.submesh0.Add(b + 3);
        }

        /// <summary>
        /// Appends a realistic architectural box volume (rooftop mechanical penthouse / HVAC chiller unit).
        /// </summary>
        public static void AppendAxisAlignedBox(MeshBuilder target, Vector3 centerBottom, float widthX, float depthZ, float heightY)
        {
            float hx = widthX * 0.5f;
            float hz = depthZ * 0.5f;
            Vector2[] poly =
            {
                new Vector2(centerBottom.x - hx, centerBottom.z - hz),
                new Vector2(centerBottom.x + hx, centerBottom.z - hz),
                new Vector2(centerBottom.x + hx, centerBottom.z + hz),
                new Vector2(centerBottom.x - hx, centerBottom.z + hz),
            };
            if (SignedArea2D(poly) < 0f) System.Array.Reverse(poly);
            AppendSolidPrism(target, poly, centerBottom.y, centerBottom.y + heightY, includeBottom: false);
        }

        /// <summary>
        /// Appends a ground-hugging polygon (park, river/canal, plaza) facing +Y, optionally draped over DEM terrain.
        /// </summary>
        public static void AppendFlatPolygon(
            MeshBuilder target,
            Vector2[] ccwPoly,
            float y,
            float uvTileMeters,
            Func<float, float, float> sampleGroundY = null)
        {
            if (ccwPoly == null || ccwPoly.Length < 3) return;
            Vector2[] workPoly = sampleGroundY != null ? SubdividePolygonEdges2D(ccwPoly, 12.0f) : ccwPoly;
            List<int> tris = TriangulateCCW(workPoly);
            if (tris.Count < 3) return;
            AppendFlatCap(target, workPoly, tris, y, faceUp: true, uvTileMeters, useSubmesh1: false, sampleGroundY);
        }

        /// <summary>
        /// Appends a smooth mitered 2D ribbon mesh following any curved/diagonal street or railway polyline.
        /// </summary>
        public static void AppendPolylineRibbon(
            MeshBuilder target,
            List<OsmPoint2D> pts,
            float width,
            float y,
            float uvLengthMeters = 12f,
            float lateralOffset = 0f,
            bool worldSpaceUV = false,
            Func<float, float, float> sampleGroundY = null)
        {
            List<Vector2> clean = SanitizePolyline2D(pts);
            AppendPolylineRibbon2D(target, clean, width, y, uvLengthMeters, lateralOffset, worldSpaceUV, sampleGroundY);
        }

        /// <summary>
        /// Smooth, corner-beveled 2D mitered ribbon mesh for roads, rails, and viaduct decks.
        /// Supports world-space UVs and optional real DEM terrain draping.
        /// </summary>
        public static void AppendPolylineRibbon2D(
            MeshBuilder target,
            List<Vector2> pts,
            float width,
            float y,
            float uvLengthMeters = 12f,
            float lateralOffset = 0f,
            bool worldSpaceUV = false,
            Func<float, float, float> sampleGroundY = null)
        {
            if (target == null || pts == null || pts.Count < 2 || width <= 0.02f) return;

            List<Vector2> workPts = sampleGroundY != null ? SubdividePolyline2D(pts, 8.0f) : pts;
            int count = workPts.Count;
            float halfW = width * 0.5f;
            int baseVert = target.verts.Count;
            float distAccum = 0f;
            float invTile = 1f / Mathf.Max(0.5f, uvLengthMeters);

            for (int i = 0; i < count; i++)
            {
                Vector2 cur = workPts[i];
                if (i > 0) distAccum += Vector2.Distance(workPts[i - 1], cur);

                Vector2 right = ComputeMiterRight2D(workPts, i, out float miterScale);
                Vector2 center = cur + right * (lateralOffset * miterScale);
                Vector2 leftP = center - right * (halfW * miterScale);
                Vector2 rightP = center + right * (halfW * miterScale);

                float yL = (sampleGroundY != null ? sampleGroundY(leftP.x, leftP.y) : 0f) + y;
                float yR = (sampleGroundY != null ? sampleGroundY(rightP.x, rightP.y) : 0f) + y;

                target.verts.Add(new Vector3(leftP.x, yL, leftP.y));
                target.verts.Add(new Vector3(rightP.x, yR, rightP.y));
                target.norms.Add(Vector3.up);
                target.norms.Add(Vector3.up);
                if (worldSpaceUV)
                {
                    target.uvs.Add(new Vector2(leftP.x * invTile, leftP.y * invTile));
                    target.uvs.Add(new Vector2(rightP.x * invTile, rightP.y * invTile));
                }
                else
                {
                    float vCoord = distAccum * invTile;
                    target.uvs.Add(new Vector2(0f, vCoord));
                    target.uvs.Add(new Vector2(1f, vCoord));
                }
            }

            for (int i = 0; i < count - 1; i++)
            {
                int l0 = baseVert + i * 2;
                int r0 = l0 + 1;
                int l1 = l0 + 2;
                int r1 = l0 + 3;
                // Left-handed +Y upward winding
                target.submesh0.Add(l0); target.submesh0.Add(l1); target.submesh0.Add(r1);
                target.submesh0.Add(l0); target.submesh0.Add(r1); target.submesh0.Add(r0);
            }
        }

        /// <summary>
        /// Extrudes a continuous watertight mitered 3D box strip along a 2D polyline (for raised curbs, bridge decks & parapets).
        /// </summary>
        public static void AppendExtrudedRibbonBox2D(
            MeshBuilder target,
            List<Vector2> pts,
            float width,
            float yBot,
            float yTop,
            float lateralOffset = 0f,
            bool includeBottom = false,
            float uvScale = 6f,
            Func<float, float, float> sampleGroundY = null)
        {
            if (target == null || pts == null || pts.Count < 2 || width <= 0.02f || yTop <= yBot) return;
            List<Vector2> workPts = sampleGroundY != null ? SubdividePolyline2D(pts, 8.0f) : pts;
            int count = workPts.Count;
            float halfW = width * 0.5f;
            var leftPts = new Vector2[count];
            var rightPts = new Vector2[count];
            var leftG = new float[count];
            var rightG = new float[count];

            for (int i = 0; i < count; i++)
            {
                Vector2 right = ComputeMiterRight2D(workPts, i, out float mScale);
                Vector2 c = workPts[i] + right * (lateralOffset * mScale);
                leftPts[i] = c - right * (halfW * mScale);
                rightPts[i] = c + right * (halfW * mScale);
                leftG[i] = sampleGroundY != null ? sampleGroundY(leftPts[i].x, leftPts[i].y) : 0f;
                rightG[i] = sampleGroundY != null ? sampleGroundY(rightPts[i].x, rightPts[i].y) : 0f;
            }

            float invUv = 1f / Mathf.Max(0.5f, uvScale);
            float h = yTop - yBot;

            for (int i = 0; i < count - 1; i++)
            {
                Vector2 l0 = leftPts[i], l1 = leftPts[i + 1];
                Vector2 r0 = rightPts[i], r1 = rightPts[i + 1];
                float gl0 = leftG[i], gl1 = leftG[i + 1];
                float gr0 = rightG[i], gr1 = rightG[i + 1];
                float lenL = Vector2.Distance(l0, l1);
                float lenR = Vector2.Distance(r0, r1);
                if (lenL < 0.02f && lenR < 0.02f) continue;

                // Top face (+Y): l0 -> l1 -> r1 -> r0
                int bt = target.verts.Count;
                target.verts.Add(new Vector3(l0.x, gl0 + yTop, l0.y));
                target.verts.Add(new Vector3(l1.x, gl1 + yTop, l1.y));
                target.verts.Add(new Vector3(r1.x, gr1 + yTop, r1.y));
                target.verts.Add(new Vector3(r0.x, gr0 + yTop, r0.y));
                for (int k = 0; k < 4; k++) target.norms.Add(Vector3.up);
                target.uvs.Add(new Vector2(l0.x * invUv, l0.y * invUv));
                target.uvs.Add(new Vector2(l1.x * invUv, l1.y * invUv));
                target.uvs.Add(new Vector2(r1.x * invUv, r1.y * invUv));
                target.uvs.Add(new Vector2(r0.x * invUv, r0.y * invUv));
                target.submesh0.Add(bt); target.submesh0.Add(bt + 1); target.submesh0.Add(bt + 2);
                target.submesh0.Add(bt); target.submesh0.Add(bt + 2); target.submesh0.Add(bt + 3);

                // Optional bottom face (-Y)
                if (includeBottom)
                {
                    int bb = target.verts.Count;
                    target.verts.Add(new Vector3(l0.x, gl0 + yBot, l0.y));
                    target.verts.Add(new Vector3(r0.x, gr0 + yBot, r0.y));
                    target.verts.Add(new Vector3(r1.x, gr1 + yBot, r1.y));
                    target.verts.Add(new Vector3(l1.x, gl1 + yBot, l1.y));
                    for (int k = 0; k < 4; k++) target.norms.Add(Vector3.down);
                    target.uvs.Add(new Vector2(l0.x * invUv, l0.y * invUv));
                    target.uvs.Add(new Vector2(r0.x * invUv, r0.y * invUv));
                    target.uvs.Add(new Vector2(r1.x * invUv, r1.y * invUv));
                    target.uvs.Add(new Vector2(l1.x * invUv, l1.y * invUv));
                    target.submesh0.Add(bb); target.submesh0.Add(bb + 1); target.submesh0.Add(bb + 2);
                    target.submesh0.Add(bb); target.submesh0.Add(bb + 2); target.submesh0.Add(bb + 3);
                }

                // Right side wall
                if (lenR > 0.02f)
                {
                    Vector3 nR = new Vector3(r1.y - r0.y, 0f, -(r1.x - r0.x)).normalized;
                    AppendSlopedWallQuad(target, r0, r1, gr0 + yBot, gr0 + yTop, gr1 + yBot, gr1 + yTop, nR, lenR * invUv, h * invUv);
                }
                // Left side wall
                if (lenL > 0.02f)
                {
                    Vector3 nL = new Vector3(l0.y - l1.y, 0f, -(l0.x - l1.x)).normalized;
                    AppendSlopedWallQuad(target, l1, l0, gl1 + yBot, gl1 + yTop, gl0 + yBot, gl0 + yTop, nL, lenL * invUv, h * invUv);
                }
            }

            // Start & end caps
            Vector2 startCap = rightPts[0] - leftPts[0];
            if (startCap.sqrMagnitude > 1e-4f)
            {
                Vector3 nStart = new Vector3(rightPts[0].y - leftPts[0].y, 0f, -(rightPts[0].x - leftPts[0].x)).normalized;
                AppendSlopedWallQuad(target, leftPts[0], rightPts[0], leftG[0] + yBot, leftG[0] + yTop, rightG[0] + yBot, rightG[0] + yTop, nStart, width * invUv, h * invUv);
            }
            int last = count - 1;
            Vector2 endCap = rightPts[last] - leftPts[last];
            if (endCap.sqrMagnitude > 1e-4f)
            {
                Vector3 nEnd = new Vector3(-(rightPts[last].y - leftPts[last].y), 0f, rightPts[last].x - leftPts[last].x).normalized;
                AppendSlopedWallQuad(target, rightPts[last], leftPts[last], rightG[last] + yBot, rightG[last] + yTop, leftG[last] + yBot, leftG[last] + yTop, nEnd, width * invUv, h * invUv);
            }
        }

        /// <summary>
        /// Smooth circular asphalt junction disc draped onto DEM terrain.
        /// </summary>
        public static void AppendFlatDisc(
            MeshBuilder target,
            Vector2 center,
            float radius,
            float y,
            float uvTileMeters = 10f,
            int sides = 14,
            Func<float, float, float> sampleGroundY = null)
        {
            if (target == null || radius <= 0.1f || sides < 6) return;
            float invTile = 1f / Mathf.Max(0.5f, uvTileMeters);
            int centerIdx = target.verts.Count;
            float cy = (sampleGroundY != null ? sampleGroundY(center.x, center.y) : 0f) + y;
            target.verts.Add(new Vector3(center.x, cy, center.y));
            target.norms.Add(Vector3.up);
            target.uvs.Add(new Vector2(center.x * invTile, center.y * invTile));

            float step = Mathf.PI * 2f / sides;
            for (int i = 0; i < sides; i++)
            {
                float a = i * step;
                float px = center.x + Mathf.Cos(a) * radius;
                float pz = center.y + Mathf.Sin(a) * radius;
                float py = (sampleGroundY != null ? sampleGroundY(px, pz) : 0f) + y;
                target.verts.Add(new Vector3(px, py, pz));
                target.norms.Add(Vector3.up);
                target.uvs.Add(new Vector2(px * invTile, pz * invTile));
            }
            for (int i = 0; i < sides; i++)
            {
                int i0 = centerIdx + 1 + i;
                int i1 = centerIdx + 1 + ((i + 1) % sides);
                target.submesh0.Add(centerIdx); target.submesh0.Add(i1); target.submesh0.Add(i0);
            }
        }

        /// <summary>
        /// Paints crisp white dashed lane dividers & solid shoulder markings along a clean road polyline.
        /// </summary>
        public static void AppendRoadLaneMarkings2D(
            MeshBuilder markingsBuilder,
            List<Vector2> pts,
            float roadWidth,
            float y,
            bool isMajor,
            Func<float, float, float> sampleGroundY = null)
        {
            if (markingsBuilder == null || pts == null || pts.Count < 2 || roadWidth < 6.4f) return;

            float dashLen = 3.2f;
            float gapLen = 4.0f;
            float endMargin = Mathf.Min(6.5f, roadWidth * 0.65f);

            for (int i = 0; i < pts.Count - 1; i++)
            {
                Vector2 a = pts[i];
                Vector2 b = pts[i + 1];
                Vector2 seg = b - a;
                float segLen = seg.magnitude;
                if (segLen < endMargin * 2f + 2.5f) continue;

                Vector2 dir = seg / segLen;
                Vector2 right = new Vector2(dir.y, -dir.x);

                float startD = (i == 0) ? endMargin : 1.5f;
                float endD = (i == pts.Count - 2) ? segLen - endMargin : segLen - 1.5f;
                if (endD <= startD + 1.5f) continue;

                if (roadWidth >= 12.0f)
                {
                    AppendTerrainStripLine(markingsBuilder, a + dir * startD - right * 0.16f, a + dir * endD - right * 0.16f, right, 0.14f, y, sampleGroundY);
                    AppendTerrainStripLine(markingsBuilder, a + dir * startD + right * 0.16f, a + dir * endD + right * 0.16f, right, 0.14f, y, sampleGroundY);

                    float subOff = roadWidth * 0.25f;
                    for (float d = startD; d < endD - 1.0f; d += dashLen + gapLen)
                    {
                        float d1 = Mathf.Min(endD, d + dashLen);
                        AppendFlatStripQuad(markingsBuilder, a + dir * d - right * subOff, a + dir * d1 - right * subOff, right, 0.14f, y, sampleGroundY);
                        AppendFlatStripQuad(markingsBuilder, a + dir * d + right * subOff, a + dir * d1 + right * subOff, right, 0.14f, y, sampleGroundY);
                    }
                }
                else
                {
                    for (float d = startD; d < endD - 1.0f; d += dashLen + gapLen)
                    {
                        float d1 = Mathf.Min(endD, d + dashLen);
                        AppendFlatStripQuad(markingsBuilder, a + dir * d, a + dir * d1, right, 0.15f, y, sampleGroundY);
                    }
                }

                if (isMajor || roadWidth >= 8.5f)
                {
                    float edgeOff = roadWidth * 0.5f - 0.36f;
                    AppendTerrainStripLine(markingsBuilder, a + dir * startD - right * edgeOff, a + dir * endD - right * edgeOff, right, 0.12f, y, sampleGroundY);
                    AppendTerrainStripLine(markingsBuilder, a + dir * startD + right * edgeOff, a + dir * endD + right * edgeOff, right, 0.12f, y, sampleGroundY);
                }
            }
        }

        private static void AppendTerrainStripLine(
            MeshBuilder target,
            Vector2 p0,
            Vector2 p1,
            Vector2 right,
            float width,
            float y,
            Func<float, float, float> sampleGroundY)
        {
            if (sampleGroundY == null)
            {
                AppendFlatStripQuad(target, p0, p1, right, width, y, null);
                return;
            }
            float len = Vector2.Distance(p0, p1);
            int segs = Mathf.Max(1, Mathf.CeilToInt(len / 8.0f));
            for (int s = 0; s < segs; s++)
            {
                Vector2 a = Vector2.Lerp(p0, p1, s / (float)segs);
                Vector2 b = Vector2.Lerp(p0, p1, (s + 1) / (float)segs);
                AppendFlatStripQuad(target, a, b, right, width, y, sampleGroundY);
            }
        }

        /// <summary>
        /// Paints a crisp 6-bar pedestrian zebra crosswalk perpendicular to roadDir2D.
        /// </summary>
        public static void AppendZebraCrosswalk(
            MeshBuilder markingsBuilder,
            Vector2 center,
            Vector2 roadDir2D,
            float roadWidth,
            float y,
            Func<float, float, float> sampleGroundY = null)
        {
            if (markingsBuilder == null || roadWidth < 5.5f) return;
            Vector2 dir = roadDir2D.normalized;
            if (dir.sqrMagnitude < 0.01f) return;
            Vector2 right = new Vector2(dir.y, -dir.x);

            float usableW = Mathf.Max(3.6f, roadWidth - 1.2f);
            int stripes = Mathf.Clamp(Mathf.RoundToInt(usableW / 1.15f), 4, 10);
            float step = usableW / stripes;
            float stripeW = step * 0.54f;
            float stripeLen = 2.6f;

            for (int k = 0; k < stripes; k++)
            {
                float off = -usableW * 0.5f + (k + 0.5f) * step;
                Vector2 sc = center + right * off;
                AppendFlatStripQuad(markingsBuilder, sc - dir * (stripeLen * 0.5f), sc + dir * (stripeLen * 0.5f), right, stripeW, y, sampleGroundY);
            }
        }

        private static void AppendFlatStripQuad(
            MeshBuilder target,
            Vector2 p0,
            Vector2 p1,
            Vector2 right,
            float width,
            float y,
            Func<float, float, float> sampleGroundY = null)
        {
            float hw = width * 0.5f;
            int b = target.verts.Count;
            Vector2 l0 = p0 - right * hw, r0 = p0 + right * hw;
            Vector2 l1 = p1 - right * hw, r1 = p1 + right * hw;
            float yl0 = (sampleGroundY != null ? sampleGroundY(l0.x, l0.y) : 0f) + y;
            float yl1 = (sampleGroundY != null ? sampleGroundY(l1.x, l1.y) : 0f) + y;
            float yr1 = (sampleGroundY != null ? sampleGroundY(r1.x, r1.y) : 0f) + y;
            float yr0 = (sampleGroundY != null ? sampleGroundY(r0.x, r0.y) : 0f) + y;
            target.verts.Add(new Vector3(l0.x, yl0, l0.y));
            target.verts.Add(new Vector3(l1.x, yl1, l1.y));
            target.verts.Add(new Vector3(r1.x, yr1, r1.y));
            target.verts.Add(new Vector3(r0.x, yr0, r0.y));
            for (int k = 0; k < 4; k++) target.norms.Add(Vector3.up);
            target.uvs.Add(new Vector2(0f, 0f));
            target.uvs.Add(new Vector2(0f, 1f));
            target.uvs.Add(new Vector2(1f, 1f));
            target.uvs.Add(new Vector2(1f, 0f));
            target.submesh0.Add(b); target.submesh0.Add(b + 1); target.submesh0.Add(b + 2);
            target.submesh0.Add(b); target.submesh0.Add(b + 2); target.submesh0.Add(b + 3);
        }

        /// <summary>
        /// Builds a smooth, continuous mitered 3D fly-under elevated viaduct / bridge draped over DEM terrain.
        /// </summary>
        public static void AppendElevatedViaduct(
            MeshBuilder deckSurfaceBuilder,
            MeshBuilder concreteBodyBuilder,
            MeshBuilder colliderBuilder,
            List<OsmPoint2D> pts,
            float width,
            float elevation,
            List<OsmViaductSpanData> outSpans,
            float arenaHalfLimit,
            Func<float, float, float> sampleGroundY = null)
        {
            List<Vector2> clean = SanitizePolyline2D(pts, minStep: 1.5f, bevelDist: 3.0f);
            if (clean.Count < 2) return;

            float deckThick = 1.45f;
            float yTop = elevation;
            float yBot = Mathf.Max(3.5f, elevation - deckThick);
            float halfW = width * 0.5f;

            // Continuous mitered top running deck surface + solid concrete box girder + left/right safety parapets
            AppendPolylineRibbon2D(deckSurfaceBuilder, clean, width - 0.85f, yTop + 0.04f, uvLengthMeters: 10f, lateralOffset: 0f, worldSpaceUV: true, sampleGroundY);
            AppendExtrudedRibbonBox2D(concreteBodyBuilder, clean, width, yBot, yTop, lateralOffset: 0f, includeBottom: true, uvScale: 8f, sampleGroundY);

            float parapetW = 0.42f;
            AppendExtrudedRibbonBox2D(concreteBodyBuilder, clean, parapetW, yTop, yTop + 0.98f, lateralOffset: -(halfW - parapetW * 0.5f), includeBottom: false, uvScale: 6f, sampleGroundY);
            AppendExtrudedRibbonBox2D(concreteBodyBuilder, clean, parapetW, yTop, yTop + 0.98f, lateralOffset: +(halfW - parapetW * 0.5f), includeBottom: false, uvScale: 6f, sampleGroundY);

            bool anyInside = false;
            for (int i = 0; i < clean.Count - 1; i++)
            {
                Vector2 a = clean[i];
                Vector2 b = clean[i + 1];
                float len = Vector2.Distance(a, b);
                if (len < 0.8f) continue;

                bool insideArena =
                    Mathf.Abs(a.x) <= arenaHalfLimit + 10f && Mathf.Abs(a.y) <= arenaHalfLimit + 10f ||
                    Mathf.Abs(b.x) <= arenaHalfLimit + 10f && Mathf.Abs(b.y) <= arenaHalfLimit + 10f;
                if (insideArena)
                {
                    anyInside = true;
                    float midG = sampleGroundY != null ? sampleGroundY((a.x + b.x) * 0.5f, (a.y + b.y) * 0.5f) : 0f;
                    outSpans?.Add(new OsmViaductSpanData
                    {
                        a = a,
                        b = b,
                        halfWidth = halfW,
                        elevation = midG + elevation
                    });
                }
            }

            if (anyInside && colliderBuilder != null)
            {
                AppendExtrudedRibbonBox2D(colliderBuilder, clean, width, yBot, yTop + 0.90f, lateralOffset: 0f, includeBottom: true, uvScale: 10f, sampleGroundY);
            }

            // Sleek cylindrical reinforced-concrete support piers every ~24m anchored cleanly into sloped terrain
            float pierSpacingAccum = 12f;
            for (int i = 0; i < clean.Count - 1; i++)
            {
                Vector2 a = clean[i];
                Vector2 b = clean[i + 1];
                float len = Vector2.Distance(a, b);
                if (len < 0.8f) continue;

                pierSpacingAccum += len;
                if (pierSpacingAccum >= 24.0f)
                {
                    pierSpacingAccum = 0f;
                    Vector2 mid = (a + b) * 0.5f;
                    float midG = sampleGroundY != null ? sampleGroundY(mid.x, mid.y) : 0f;
                    float pierBaseY = midG - 1.5f;
                    float pierHeight = (midG + yBot + 0.25f) - pierBaseY;
                    float pierR = Mathf.Clamp(width * 0.11f, 0.72f, 1.15f);
                    AppendCylinderPrism(concreteBodyBuilder, new Vector3(mid.x, pierBaseY, mid.y), pierR * 1.12f, pierR * 0.95f, pierHeight, sides: 8, capTop: false);
                    bool insideArena = Mathf.Abs(mid.x) <= arenaHalfLimit + 10f && Mathf.Abs(mid.y) <= arenaHalfLimit + 10f;
                    if (insideArena && colliderBuilder != null)
                    {
                        AppendCylinderPrism(colliderBuilder, new Vector3(mid.x, pierBaseY, mid.y), pierR * 1.1f, pierR, pierHeight, sides: 6, capTop: false);
                    }
                }
            }
        }

        private static void AppendSolidPrism(MeshBuilder target, Vector2[] ccwPoly, float yBot, float yTop, bool includeBottom)
        {
            int n = ccwPoly.Length;
            float h = yTop - yBot;
            for (int i = 0; i < n; i++)
            {
                Vector2 p0 = ccwPoly[i];
                Vector2 p1 = ccwPoly[(i + 1) % n];
                float len = Vector2.Distance(p0, p1);
                if (len < 0.02f) continue;
                Vector3 outNorm = new Vector3(p1.y - p0.y, 0f, -(p1.x - p0.x)).normalized;
                AppendWallQuad(target, p0, p1, yBot, yTop, outNorm, len / 6f, h / 6f, toSubmesh0: true);
            }

            List<int> capTris = TriangulateCCW(ccwPoly);
            if (capTris.Count >= 3)
            {
                AppendFlatCap(target, ccwPoly, capTris, yTop, faceUp: true, 8f, useSubmesh1: false);
                if (includeBottom)
                {
                    AppendFlatCap(target, ccwPoly, capTris, yBot, faceUp: false, 8f, useSubmesh1: false);
                }
            }
        }

        private static void AppendWallQuad(
            MeshBuilder target,
            Vector2 p0,
            Vector2 p1,
            float y0,
            float y1,
            Vector3 outNorm,
            float uEnd,
            float vTop,
            bool toSubmesh0)
        {
            int b = target.verts.Count;
            target.verts.Add(new Vector3(p0.x, y0, p0.y));
            target.verts.Add(new Vector3(p0.x, y1, p0.y));
            target.verts.Add(new Vector3(p1.x, y1, p1.y));
            target.verts.Add(new Vector3(p1.x, y0, p1.y));

            target.norms.Add(outNorm);
            target.norms.Add(outNorm);
            target.norms.Add(outNorm);
            target.norms.Add(outNorm);

            target.uvs.Add(new Vector2(0f, 0f));
            target.uvs.Add(new Vector2(0f, vTop));
            target.uvs.Add(new Vector2(uEnd, vTop));
            target.uvs.Add(new Vector2(uEnd, 0f));

            List<int> dst = toSubmesh0 ? target.submesh0 : target.submesh1;
            dst.Add(b); dst.Add(b + 1); dst.Add(b + 2);
            dst.Add(b); dst.Add(b + 2); dst.Add(b + 3);
        }

        private static void AppendFlatCapOrtho(
            MeshBuilder target,
            Vector2[] ccwPoly,
            List<int> ccwTris,
            float y,
            bool faceUp,
            bool useSubmesh1)
        {
            int baseV = target.verts.Count;
            Vector3 nrm = faceUp ? Vector3.up : Vector3.down;
            float half = OrthoSpanMeters * 0.5f;
            float invSpan = 1f / OrthoSpanMeters;

            for (int i = 0; i < ccwPoly.Length; i++)
            {
                Vector2 p = ccwPoly[i];
                target.verts.Add(new Vector3(p.x, y, p.y));
                target.norms.Add(nrm);
                target.uvs.Add(new Vector2(
                    Mathf.Clamp01((p.x + half) * invSpan),
                    Mathf.Clamp01((p.y + half) * invSpan)));
            }

            List<int> dst = useSubmesh1 ? target.submesh1 : target.submesh0;
            for (int t = 0; t < ccwTris.Count; t += 3)
            {
                int i0 = baseV + ccwTris[t];
                int i1 = baseV + ccwTris[t + 1];
                int i2 = baseV + ccwTris[t + 2];
                if (faceUp)
                {
                    dst.Add(i0); dst.Add(i2); dst.Add(i1);
                }
                else
                {
                    dst.Add(i0); dst.Add(i1); dst.Add(i2);
                }
            }
        }

        private static void AppendFlatCap(
            MeshBuilder target,
            Vector2[] ccwPoly,
            List<int> ccwTris,
            float y,
            bool faceUp,
            float uvTileMeters,
            bool useSubmesh1,
            Func<float, float, float> sampleGroundY = null)
        {
            int baseV = target.verts.Count;
            Vector3 nrm = faceUp ? Vector3.up : Vector3.down;
            float invTile = 1f / Mathf.Max(0.5f, uvTileMeters);

            for (int i = 0; i < ccwPoly.Length; i++)
            {
                Vector2 p = ccwPoly[i];
                float py = (sampleGroundY != null ? sampleGroundY(p.x, p.y) : 0f) + y;
                target.verts.Add(new Vector3(p.x, py, p.y));
                target.norms.Add(nrm);
                target.uvs.Add(new Vector2(p.x * invTile, p.y * invTile));
            }

            List<int> dst = useSubmesh1 ? target.submesh1 : target.submesh0;
            for (int t = 0; t < ccwTris.Count; t += 3)
            {
                int i0 = baseV + ccwTris[t];
                int i1 = baseV + ccwTris[t + 1];
                int i2 = baseV + ccwTris[t + 2];
                if (faceUp)
                {
                    // Left-handed +Y upward winding for CCW 2D ear
                    dst.Add(i0); dst.Add(i2); dst.Add(i1);
                }
                else
                {
                    dst.Add(i0); dst.Add(i1); dst.Add(i2);
                }
            }
        }

        private static Vector2 ComputeMiterRight2D(List<Vector2> pts, int idx, out float miterScale)
        {
            int n = pts.Count;
            Vector2 dPrev = Vector2.zero;
            Vector2 dNext = Vector2.zero;

            if (idx > 0)
            {
                Vector2 v = pts[idx] - pts[idx - 1];
                if (v.sqrMagnitude > 1e-6f) dPrev = v.normalized;
            }
            if (idx < n - 1)
            {
                Vector2 v = pts[idx + 1] - pts[idx];
                if (v.sqrMagnitude > 1e-6f) dNext = v.normalized;
            }

            Vector2 dir;
            if (dPrev.sqrMagnitude > 0.5f && dNext.sqrMagnitude > 0.5f)
            {
                Vector2 n1 = new Vector2(dPrev.y, -dPrev.x);
                Vector2 n2 = new Vector2(dNext.y, -dNext.x);
                Vector2 avg = n1 + n2;
                if (avg.sqrMagnitude < 1e-4f)
                {
                    miterScale = 1f;
                    return n1;
                }
                Vector2 miter = avg.normalized;
                float denom = Mathf.Max(0.65f, Vector2.Dot(miter, n1));
                miterScale = Mathf.Min(1.45f, 1f / denom);
                return miter;
            }

            dir = dNext.sqrMagnitude > 0.5f ? dNext : (dPrev.sqrMagnitude > 0.5f ? dPrev : Vector2.up);
            miterScale = 1f;
            return new Vector2(dir.y, -dir.x);
        }

        /// <summary>
        /// Appends a tapered vertical cylinder/prism (tree trunks, masts, poles, portals).
        /// </summary>
        public static void AppendCylinderPrism(
            MeshBuilder target,
            Vector3 bottomCenter,
            float rBottom,
            float rTop,
            float height,
            int sides = 7,
            bool capTop = true)
        {
            if (target == null || height <= 0.02f || sides < 3) return;
            float y0 = bottomCenter.y;
            float y1 = y0 + height;
            float step = Mathf.PI * 2f / sides;
            float uPerSide = 1f / sides;
            float vTop = height / Mathf.Max(0.4f, rBottom * 6f);

            for (int i = 0; i < sides; i++)
            {
                float a0 = i * step;
                float a1 = (i + 1) * step;
                float c0 = Mathf.Cos(a0), s0 = Mathf.Sin(a0);
                float c1 = Mathf.Cos(a1), s1 = Mathf.Sin(a1);

                Vector3 v00 = new Vector3(bottomCenter.x + c0 * rBottom, y0, bottomCenter.z + s0 * rBottom);
                Vector3 v01 = new Vector3(bottomCenter.x + c0 * rTop, y1, bottomCenter.z + s0 * rTop);
                Vector3 v11 = new Vector3(bottomCenter.x + c1 * rTop, y1, bottomCenter.z + s1 * rTop);
                Vector3 v10 = new Vector3(bottomCenter.x + c1 * rBottom, y0, bottomCenter.z + s1 * rBottom);

                Vector3 n0 = new Vector3(c0, 0f, s0);
                Vector3 n1 = new Vector3(c1, 0f, s1);

                int b = target.verts.Count;
                target.verts.Add(v00); target.verts.Add(v01); target.verts.Add(v11); target.verts.Add(v10);
                target.norms.Add(n0); target.norms.Add(n0); target.norms.Add(n1); target.norms.Add(n1);
                target.uvs.Add(new Vector2(i * uPerSide, 0f));
                target.uvs.Add(new Vector2(i * uPerSide, vTop));
                target.uvs.Add(new Vector2((i + 1) * uPerSide, vTop));
                target.uvs.Add(new Vector2((i + 1) * uPerSide, 0f));

                // Outward-facing winding for +Y CCW ring in Unity left-handed coordinates
                target.submesh0.Add(b); target.submesh0.Add(b + 2); target.submesh0.Add(b + 1);
                target.submesh0.Add(b); target.submesh0.Add(b + 3); target.submesh0.Add(b + 2);
            }

            if (capTop && rTop > 0.01f)
            {
                int centerIdx = target.verts.Count;
                target.verts.Add(new Vector3(bottomCenter.x, y1, bottomCenter.z));
                target.norms.Add(Vector3.up);
                target.uvs.Add(new Vector2(0.5f, 0.5f));
                for (int i = 0; i < sides; i++)
                {
                    float a = i * step;
                    target.verts.Add(new Vector3(bottomCenter.x + Mathf.Cos(a) * rTop, y1, bottomCenter.z + Mathf.Sin(a) * rTop));
                    target.norms.Add(Vector3.up);
                    target.uvs.Add(new Vector2(0.5f + Mathf.Cos(a) * 0.5f, 0.5f + Mathf.Sin(a) * 0.5f));
                }
                for (int i = 0; i < sides; i++)
                {
                    int i0 = centerIdx + 1 + i;
                    int i1 = centerIdx + 1 + ((i + 1) % sides);
                    target.submesh0.Add(centerIdx); target.submesh0.Add(i1); target.submesh0.Add(i0);
                }
            }
        }

        /// <summary>
        /// Appends a 3D oriented prism/tube between p0 and p1 (arms, branches, cables, trusses).
        /// </summary>
        public static void AppendOrientedBeam(
            MeshBuilder target,
            Vector3 p0,
            Vector3 p1,
            float radius,
            int sides = 4)
        {
            if (target == null || radius <= 0.005f || sides < 3) return;
            Vector3 d = p1 - p0;
            float len = d.magnitude;
            if (len < 0.02f) return;

            Vector3 fwd = d / len;
            Vector3 refUp = Mathf.Abs(Vector3.Dot(fwd, Vector3.up)) > 0.92f ? Vector3.right : Vector3.up;
            Vector3 right = Vector3.Cross(refUp, fwd).normalized;
            Vector3 up = Vector3.Cross(fwd, right).normalized;

            float step = Mathf.PI * 2f / sides;
            float vLen = len / Mathf.Max(0.5f, radius * 8f);

            for (int i = 0; i < sides; i++)
            {
                float a0 = i * step;
                float a1 = (i + 1) * step;
                Vector3 n0 = right * Mathf.Cos(a0) + up * Mathf.Sin(a0);
                Vector3 n1 = right * Mathf.Cos(a1) + up * Mathf.Sin(a1);

                int b = target.verts.Count;
                target.verts.Add(p0 + n0 * radius);
                target.verts.Add(p1 + n0 * radius);
                target.verts.Add(p1 + n1 * radius);
                target.verts.Add(p0 + n1 * radius);
                target.norms.Add(n0); target.norms.Add(n0); target.norms.Add(n1); target.norms.Add(n1);
                target.uvs.Add(new Vector2(0f, 0f));
                target.uvs.Add(new Vector2(0f, vLen));
                target.uvs.Add(new Vector2(1f, vLen));
                target.uvs.Add(new Vector2(1f, 0f));

                // Outward-facing CW winding in Unity left-handed coordinates
                target.submesh0.Add(b); target.submesh0.Add(b + 2); target.submesh0.Add(b + 1);
                target.submesh0.Add(b); target.submesh0.Add(b + 3); target.submesh0.Add(b + 2);
            }
        }

        /// <summary>
        /// Appends a realistic sagged parabolic overhead cable/wire plus a LiDAR-detectable physics collider ribbon.
        /// </summary>
        public static void AppendCatenaryCable(
            MeshBuilder visualBuilder,
            MeshBuilder colliderBuilder,
            Vector3 p0,
            Vector3 p1,
            float sag,
            int segments = 7,
            float visualRadius = 0.065f,
            float colliderRadius = 0.24f)
        {
            if (segments < 2) segments = 2;
            Vector3 prev = p0;
            for (int s = 1; s <= segments; s++)
            {
                float t = s / (float)segments;
                Vector3 cur = Vector3.Lerp(p0, p1, t);
                cur.y -= 4f * sag * t * (1f - t);

                if (visualBuilder != null)
                {
                    AppendOrientedBeam(visualBuilder, prev, cur, visualRadius, sides: 4);
                }
                if (colliderBuilder != null)
                {
                    AppendOrientedBeam(colliderBuilder, prev, cur, colliderRadius, sides: 4);
                }
                prev = cur;
            }
        }

        /// <summary>
        /// Appends a sculpted low-poly organic foliage lobe (irregular jittered UV-mapped faceted ellipsoid)
        /// that reads as natural sunlit leaf clusters rather than a primitive sphere.
        /// </summary>
        public static void AppendOrganicFoliageLobe(
            MeshBuilder target,
            Vector3 center,
            float rx,
            float ry,
            float rz,
            System.Random rng,
            int lonSegs = 7,
            int latSegs = 5)
        {
            if (target == null) return;
            var ringOffsets = new float[(latSegs + 1) * (lonSegs + 1)];
            for (int i = 0; i < ringOffsets.Length; i++)
            {
                ringOffsets[i] = 0.84f + (float)rng.NextDouble() * 0.30f;
            }

            int baseV = target.verts.Count;
            for (int lat = 0; lat <= latSegs; lat++)
            {
                float v = lat / (float)latSegs;
                float phi = (v - 0.5f) * Mathf.PI;
                float cosPhi = Mathf.Cos(phi);
                float sinPhi = Mathf.Sin(phi);

                for (int lon = 0; lon <= lonSegs; lon++)
                {
                    int wrapLon = lon % lonSegs;
                    float u = lon / (float)lonSegs;
                    float theta = wrapLon * (Mathf.PI * 2f / lonSegs);
                    float jitter = (lat == 0 || lat == latSegs) ? 0.94f : ringOffsets[lat * (lonSegs + 1) + wrapLon];

                    Vector3 unit = new Vector3(cosPhi * Mathf.Cos(theta), sinPhi, cosPhi * Mathf.Sin(theta));
                    // Slightly flatter bottom canopy & puffy upper crown
                    float yScale = sinPhi < 0f ? ry * 0.78f : ry;
                    Vector3 pos = center + new Vector3(unit.x * rx * jitter, unit.y * yScale * jitter, unit.z * rz * jitter);

                    // Bias normals softly upward so foliage catches daylight sky nicely
                    Vector3 nrm = (unit + Vector3.up * 0.28f).normalized;
                    target.verts.Add(pos);
                    target.norms.Add(nrm);
                    target.uvs.Add(new Vector2(u * (rx * 0.85f), v * (ry * 0.85f)));
                }
            }

            int stride = lonSegs + 1;
            for (int lat = 0; lat < latSegs; lat++)
            {
                for (int lon = 0; lon < lonSegs; lon++)
                {
                    int i00 = baseV + lat * stride + lon;
                    int i01 = i00 + 1;
                    int i10 = i00 + stride;
                    int i11 = i10 + 1;

                    target.submesh0.Add(i00); target.submesh0.Add(i01); target.submesh0.Add(i11);
                    target.submesh0.Add(i00); target.submesh0.Add(i11); target.submesh0.Add(i10);
                }
            }
        }

        /// <summary>
        /// Appends a realistic multi-tier urban tree (tapered bark trunk + 3 upper branches + 4-5 organic
        /// faceted foliage crown clusters + lightweight physics obstacle collider).
        /// species: 0 = broad European plane/oak, 1 = rounded park linden, 2 = slender Mediterranean cypress.
        /// </summary>
        public static void AppendOrganicTree(
            MeshBuilder trunkBuilder,
            MeshBuilder canopyBuilder,
            MeshBuilder colliderBuilder,
            Vector3 groundPos,
            float totalHeight,
            float crownRadius,
            int species,
            System.Random rng)
        {
            float trunkH = species == 2 ? totalHeight * 0.28f : totalHeight * 0.42f;
            float trunkR = Mathf.Clamp(crownRadius * 0.11f, 0.18f, 0.42f);

            // Tapered bark trunk
            AppendCylinderPrism(trunkBuilder, groundPos, trunkR * 1.25f, trunkR * 0.68f, trunkH + 0.6f, sides: 7, capTop: false);

            // 3 angled structural limbs extending into crown (broad/rounded species)
            if (species != 2)
            {
                Vector3 fork = groundPos + new Vector3(0f, trunkH * 0.85f, 0f);
                float baseYaw = (float)rng.NextDouble() * Mathf.PI * 2f;
                for (int b = 0; b < 3; b++)
                {
                    float ang = baseYaw + b * (Mathf.PI * 2f / 3f) + ((float)rng.NextDouble() - 0.5f) * 0.35f;
                    float reach = crownRadius * (0.48f + (float)rng.NextDouble() * 0.20f);
                    float rise = totalHeight * (0.20f + (float)rng.NextDouble() * 0.12f);
                    Vector3 tip = fork + new Vector3(Mathf.Cos(ang) * reach, rise, Mathf.Sin(ang) * reach);
                    AppendOrientedBeam(trunkBuilder, fork, tip, trunkR * 0.42f, sides: 5);
                }
            }

            // Multi-lobe organic foliage crown
            float crownCenterY = groundPos.y + trunkH + (totalHeight - trunkH) * 0.48f;
            float crownHalfH = (totalHeight - trunkH) * 0.54f;

            if (species == 2)
            {
                // Tall slender Mediterranean cypress / poplar (3 stacked tapered lobes)
                float r = crownRadius * 0.55f;
                AppendOrganicFoliageLobe(canopyBuilder, new Vector3(groundPos.x, groundPos.y + totalHeight * 0.42f, groundPos.z), r * 1.05f, totalHeight * 0.26f, r * 1.05f, rng, 7, 5);
                AppendOrganicFoliageLobe(canopyBuilder, new Vector3(groundPos.x, groundPos.y + totalHeight * 0.68f, groundPos.z), r * 0.85f, totalHeight * 0.25f, r * 0.85f, rng, 7, 5);
                AppendOrganicFoliageLobe(canopyBuilder, new Vector3(groundPos.x, groundPos.y + totalHeight * 0.88f, groundPos.z), r * 0.52f, totalHeight * 0.18f, r * 0.52f, rng, 6, 4);
            }
            else
            {
                // Central dominant crown + 3-4 asymmetrically offset sub-clusters for natural urban tree silhouette
                AppendOrganicFoliageLobe(
                    canopyBuilder,
                    new Vector3(groundPos.x, crownCenterY + crownHalfH * 0.14f, groundPos.z),
                    crownRadius * 0.82f, crownHalfH * 0.85f, crownRadius * 0.82f, rng, 7, 5);

                int subLobes = species == 0 ? 4 : 3;
                float a0 = (float)rng.NextDouble() * Mathf.PI * 2f;
                for (int k = 0; k < subLobes; k++)
                {
                    float ang = a0 + k * (Mathf.PI * 2f / subLobes) + ((float)rng.NextDouble() - 0.5f) * 0.45f;
                    float offR = crownRadius * (0.38f + (float)rng.NextDouble() * 0.22f);
                    float offY = ((float)rng.NextDouble() - 0.35f) * crownHalfH * 0.62f;
                    float subR = crownRadius * (0.52f + (float)rng.NextDouble() * 0.20f);
                    float subH = crownHalfH * (0.55f + (float)rng.NextDouble() * 0.22f);
                    Vector3 lc = new Vector3(groundPos.x + Mathf.Cos(ang) * offR, crownCenterY + offY, groundPos.z + Mathf.Sin(ang) * offR);
                    AppendOrganicFoliageLobe(canopyBuilder, lc, subR, subH, subR * (0.88f + (float)rng.NextDouble() * 0.24f), rng, 6, 4);
                }
            }

            // Lightweight physics obstacle collider (trunk + simplified crown cylinder)
            if (colliderBuilder != null)
            {
                float colTrunkR = Mathf.Max(0.32f, trunkR * 1.1f);
                AppendCylinderPrism(colliderBuilder, groundPos, colTrunkR, colTrunkR, trunkH, sides: 5, capTop: false);
                float colCrownR = species == 2 ? crownRadius * 0.52f : crownRadius * 0.86f;
                AppendCylinderPrism(
                    colliderBuilder,
                    new Vector3(groundPos.x, groundPos.y + trunkH * 0.92f, groundPos.z),
                    colCrownR, colCrownR * 0.72f, totalHeight - trunkH * 0.92f, sides: 6, capTop: true);
            }
        }

        /// <summary>
        /// Appends a realistic cantilever 3-aspect traffic light gantry (vertical steel mast + 4.4m overhang arm
        /// + matte housing + red/amber/green signal lenses + obstacle collider).
        /// </summary>
        public static void AppendTrafficLightGantry(
            MeshBuilder metalBuilder,
            MeshBuilder housingBuilder,
            MeshBuilder redLensBuilder,
            MeshBuilder amberLensBuilder,
            MeshBuilder greenLensBuilder,
            MeshBuilder colliderBuilder,
            Vector3 groundPos,
            Vector2 armDir2D,
            int activePhase)
        {
            Vector3 armDir = new Vector3(armDir2D.x, 0f, armDir2D.y).normalized;
            if (armDir.sqrMagnitude < 0.01f) armDir = Vector3.right;
            Vector3 sideDir = Vector3.Cross(Vector3.up, armDir).normalized;

            const float poleH = 6.5f;
            const float armLen = 4.4f;
            const float armY = 5.95f;

            // Vertical mast + base flange + horizontal cantilever arm
            AppendCylinderPrism(metalBuilder, groundPos, 0.24f, 0.20f, 0.55f, sides: 6, capTop: true);
            AppendCylinderPrism(metalBuilder, groundPos, 0.14f, 0.11f, poleH, sides: 6, capTop: true);
            Vector3 armStart = groundPos + new Vector3(0f, armY, 0f);
            Vector3 armEnd = armStart + armDir * armLen;
            AppendOrientedBeam(metalBuilder, armStart, armEnd, 0.095f, sides: 5);
            // Diagonal gusset brace
            AppendOrientedBeam(metalBuilder, groundPos + new Vector3(0f, armY - 0.85f, 0f), armStart + armDir * 1.15f, 0.055f, sides: 4);

            // Overhead horizontal signal head & mast-mounted pedestrian/driver signal head
            Vector3 headCenter = armStart + armDir * (armLen * 0.68f) + new Vector3(0f, -0.34f, 0f);
            AppendAxisAlignedBox(housingBuilder, headCenter - new Vector3(0f, 0.55f, 0f), 0.42f, 0.42f, 1.10f);

            // 3 vertical signal lenses facing oncoming lane (±sideDir)
            Vector3 lensFace = sideDir * 0.23f;
            MeshBuilder[] lensBuilders = { redLensBuilder, amberLensBuilder, greenLensBuilder };
            float[] lensOffsetsY = { 0.32f, 0.0f, -0.32f };
            for (int k = 0; k < 3; k++)
            {
                MeshBuilder dst = (k == activePhase && lensBuilders[k] != null) ? lensBuilders[k] : housingBuilder;
                if (dst == null) continue;
                Vector3 lp = headCenter + new Vector3(0f, lensOffsetsY[k] - 0.10f, 0f) + lensFace;
                AppendAxisAlignedBox(dst, lp, 0.20f, 0.20f, 0.20f);
                Vector3 lpBack = headCenter + new Vector3(0f, lensOffsetsY[k] - 0.10f, 0f) - lensFace;
                AppendAxisAlignedBox(dst, lpBack, 0.20f, 0.20f, 0.20f);
            }

            // Secondary pole-mounted signal box at 3.3m height
            Vector3 sideBox = groundPos + new Vector3(0f, 3.05f, 0f) + armDir * 0.22f;
            AppendAxisAlignedBox(housingBuilder, sideBox, 0.34f, 0.34f, 0.92f);

            // Real obstacle collider on mast + cantilever arm
            if (colliderBuilder != null)
            {
                AppendCylinderPrism(colliderBuilder, groundPos, 0.24f, 0.22f, poleH, sides: 5, capTop: true);
                AppendOrientedBeam(colliderBuilder, armStart, armEnd, 0.28f, sides: 4);
            }
        }

        /// <summary>
        /// Appends a sleek boulevard streetlight pole (7.6m tapered steel mast + angled arm + LED luminaire + collider).
        /// </summary>
        public static void AppendStreetlightPole(
            MeshBuilder metalBuilder,
            MeshBuilder lampBuilder,
            MeshBuilder colliderBuilder,
            Vector3 groundPos,
            Vector2 armDir2D,
            float poleH = 7.6f)
        {
            Vector3 armDir = new Vector3(armDir2D.x, 0f, armDir2D.y).normalized;
            if (armDir.sqrMagnitude < 0.01f) armDir = Vector3.right;

            AppendCylinderPrism(metalBuilder, groundPos, 0.15f, 0.085f, poleH, sides: 6, capTop: true);
            Vector3 top = groundPos + new Vector3(0f, poleH - 0.10f, 0f);
            Vector3 tip = top + armDir * 1.75f + new Vector3(0f, 0.32f, 0f);
            AppendOrientedBeam(metalBuilder, top, tip, 0.06f, sides: 4);

            // Slim modern LED luminaire head
            AppendAxisAlignedBox(metalBuilder, tip - new Vector3(0f, 0.05f, 0f), 0.38f, 0.56f, 0.14f);
            if (lampBuilder != null)
            {
                AppendAxisAlignedBox(lampBuilder, tip - new Vector3(0f, 0.12f, 0f), 0.30f, 0.44f, 0.08f);
            }

            if (colliderBuilder != null)
            {
                AppendCylinderPrism(colliderBuilder, groundPos, 0.22f, 0.18f, poleH + 0.3f, sides: 5, capTop: true);
                AppendOrientedBeam(colliderBuilder, top, tip, 0.22f, sides: 4);
            }
        }

        /// <summary>
        /// Appends a realistic rooftop 5G / cellular telecom lattice mast + 3 white sector-panel antennas
        /// + parabolic microwave dish + aviation strobe + physics obstacle collider.
        /// </summary>
        public static void AppendRooftopTelecomMast(
            MeshBuilder metalBuilder,
            MeshBuilder panelBuilder,
            MeshBuilder beaconBuilder,
            MeshBuilder colliderBuilder,
            Vector3 roofPos,
            float mastHeight,
            System.Random rng)
        {
            // Equipment cabinet beside mast base
            AppendAxisAlignedBox(metalBuilder, roofPos + new Vector3(1.1f, 0f, 0.5f), 1.25f, 0.90f, 1.55f);

            // Central steel lattice column + 3 tripod base struts
            AppendCylinderPrism(metalBuilder, roofPos, 0.24f, 0.11f, mastHeight, sides: 6, capTop: true);
            float yaw0 = (float)rng.NextDouble() * Mathf.PI * 2f;
            for (int k = 0; k < 3; k++)
            {
                float a = yaw0 + k * (Mathf.PI * 2f / 3f);
                Vector3 foot = roofPos + new Vector3(Mathf.Cos(a) * 1.35f, 0f, Mathf.Sin(a) * 1.35f);
                Vector3 braceTop = roofPos + new Vector3(0f, Mathf.Min(3.2f, mastHeight * 0.36f), 0f);
                AppendOrientedBeam(metalBuilder, foot, braceTop, 0.065f, sides: 4);

                // Upper 5G directional sector-panel antenna
                Vector3 panelOut = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
                Vector3 mount = roofPos + new Vector3(0f, mastHeight * 0.78f, 0f) + panelOut * 0.62f;
                AppendOrientedBeam(metalBuilder, roofPos + new Vector3(0f, mastHeight * 0.78f, 0f), mount, 0.045f, sides: 4);
                AppendAxisAlignedBox(panelBuilder, mount - new Vector3(0f, 0.85f, 0f), 0.34f, 0.34f, 1.75f);
            }

            // Microwave backhaul drum dish at mid-upper mast
            float dishAng = yaw0 + 0.6f;
            Vector3 dishPos = roofPos + new Vector3(Mathf.Cos(dishAng) * 0.52f, mastHeight * 0.55f, Mathf.Sin(dishAng) * 0.52f);
            AppendAxisAlignedBox(panelBuilder, dishPos - new Vector3(0f, 0.38f, 0f), 0.78f, 0.78f, 0.78f);

            // Red aviation warning strobe at tip
            if (beaconBuilder != null)
            {
                AppendAxisAlignedBox(beaconBuilder, roofPos + new Vector3(0f, mastHeight, 0f), 0.32f, 0.32f, 0.36f);
            }

            // Real collidable obstacle column (radius 0.48m so 0.24m LiDAR SphereCast detects cleanly)
            if (colliderBuilder != null)
            {
                AppendCylinderPrism(colliderBuilder, roofPos, 0.55f, 0.42f, mastHeight + 0.4f, sides: 6, capTop: true);
            }
        }

        /// <summary>
        /// Appends a railway/tram overhead catenary H-frame steel portal gantry across a track.
        /// </summary>
        public static void AppendRailCatenaryPortal(
            MeshBuilder metalBuilder,
            MeshBuilder colliderBuilder,
            Vector3 trackCenter,
            Vector2 rightDir2D,
            float halfSpan,
            float portalHeight = 8.2f)
        {
            Vector3 r = new Vector3(rightDir2D.x, 0f, rightDir2D.y).normalized;
            Vector3 leftFoot = trackCenter - r * halfSpan;
            Vector3 rightFoot = trackCenter + r * halfSpan;

            AppendCylinderPrism(metalBuilder, leftFoot, 0.16f, 0.13f, portalHeight, sides: 4, capTop: true);
            AppendCylinderPrism(metalBuilder, rightFoot, 0.16f, 0.13f, portalHeight, sides: 4, capTop: true);
            Vector3 leftTop = leftFoot + new Vector3(0f, portalHeight - 0.35f, 0f);
            Vector3 rightTop = rightFoot + new Vector3(0f, portalHeight - 0.35f, 0f);
            AppendOrientedBeam(metalBuilder, leftTop, rightTop, 0.14f, sides: 4);

            if (colliderBuilder != null)
            {
                AppendCylinderPrism(colliderBuilder, leftFoot, 0.26f, 0.24f, portalHeight, sides: 4, capTop: true);
                AppendCylinderPrism(colliderBuilder, rightFoot, 0.26f, 0.24f, portalHeight, sides: 4, capTop: true);
                AppendOrientedBeam(colliderBuilder, leftTop, rightTop, 0.28f, sides: 4);
            }
        }

        /// <summary>
        /// Computes 2D segment intersection between (a0,a1) and (b0,b1), returning true if they intersect strictly inside both segments.
        /// </summary>
        public static bool TrySegmentIntersect2D(Vector2 a0, Vector2 a1, Vector2 b0, Vector2 b1, out Vector2 hit)
        {
            Vector2 da = a1 - a0;
            Vector2 db = b1 - b0;
            float denom = Cross2D(da, db);
            if (Mathf.Abs(denom) < 1e-4f)
            {
                hit = Vector2.zero;
                return false;
            }
            Vector2 diff = b0 - a0;
            float t = Cross2D(diff, db) / denom;
            float u = Cross2D(diff, da) / denom;
            if (t >= 0.05f && t <= 0.95f && u >= 0.05f && u <= 0.95f)
            {
                hit = a0 + da * t;
                return true;
            }
            hit = Vector2.zero;
            return false;
        }

        private static float Cross2D(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;

        private static bool PointInTriangle2D(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            float c1 = Cross2D(b - a, p - a);
            float c2 = Cross2D(c - b, p - b);
            float c3 = Cross2D(a - c, p - c);
            return c1 >= -1e-5f && c2 >= -1e-5f && c3 >= -1e-5f;
        }
    }
}
