using System;
using System.Collections.Generic;
using System.Numerics;
using CodeWalker.GameFiles;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Mesh;
using GTA5toMTA.Core.RenderWare;

namespace GTA5toMTA.Core.Collision
{
    public static class ColConverter
    {
        public static ColModelData Convert(
            Bounds bounds,
            MeshData visualMesh,
            string name,
            ConversionConfig config,
            List<string> warnings)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));

            if (bounds != null)
            {
                // Pivot offset is applied before quantising, so geometry far from the source origin is not clamped.
                var pivot = visualMesh?.AppliedPivotOffset ?? Vector3.Zero;
                var set = CollectPrimitives(bounds, Matrix4x4.CreateScale(config.ScaleFactor));
                var surfaces = SurfaceMapper.FromConfig(config, warnings);
                var col = ToColModel(set, Matrix4x4.CreateTranslation(pivot), name, surfaces, warnings);
                if (col.Spheres.Count > 0 || col.Boxes.Count > 0 || col.Faces.Count > 0)
                {
                    string surf = surfaces.Summary();
                    if (surf != null && warnings != null && !warnings.Contains(surf)) warnings.Add(surf);
                    return col;
                }
                warnings?.Add("Source Bounds contained no usable collision primitives/polygons; falling back.");
            }

            if (config.CollisionMode == CollisionMode.YbnOnly || visualMesh == null || visualMesh.Vertices.Count == 0)
                return null;

            if (config.CollisionMode == CollisionMode.YbnOrConvexHull)
            {
                warnings?.Add("No YBN/embedded collision found; generated convex hull fallback collision.");
                return MarkFallback(BuildConvexHullFallback(visualMesh, name));
            }

            if (config.CollisionMode == CollisionMode.YbnOrAuto)
            {
                var bb = BoundingBox3.FromVertices(visualMesh.Vertices);
                var ext = bb.Max - bb.Min;
                if (Math.Max(ext.X, Math.Max(ext.Y, ext.Z)) >= config.MeshCollisionMinSize)
                {
                    var meshCol = RenderMeshCollision.Build(visualMesh, name, config, out var log);
                    if (meshCol != null && meshCol.Faces.Count > 0)
                    {
                        warnings?.Add($"No YBN/embedded collision found; built collision from the render mesh (hollow, doorways open): {log}");
                        return MarkFallback(meshCol);
                    }
                }
            }

            warnings?.Add("No YBN/embedded collision found; generated bounding box fallback collision.");
            return MarkFallback(BuildBoxFallback(visualMesh, name));
        }

        private static ColModelData MarkFallback(ColModelData col)
        {
            if (col != null) col.IsFallback = true;
            return col;
        }

        public static ColModelData ConvertVehicleBounds(
            FragType frag,
            Bounds fallbackBounds,
            BoundingBox3 vehicleBounds,
            MeshData visualProxy,
            string name,
            ConversionConfig config,
            List<string> warnings,
            bool recessDoorways = true)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));

            var physLod = frag?.PhysicsLODGroup?.PhysicsLOD1;
            var rootBounds = fallbackBounds ?? physLod?.Bound ?? frag?.Drawable?.Bound;
            ColModelData col = null;

            if (rootBounds is BoundComposite comp && comp.Children?.data_items != null && physLod?.Children?.data_items != null)
            {
                var physChildren = physLod.Children.data_items;
                var transforms = comp.ChildrenTransformation1 ?? comp.ChildrenTransformation2;
                var set = new ColPrimitiveSet();
                int skippedChildren = 0;

                for (int i = 0; i < comp.Children.data_items.Length; i++)
                {
                    var childBound = comp.Children.data_items[i];
                    if (childBound == null) continue;

                    string gName = (i < physChildren.Length ? physChildren[i]?.GroupName : null) ?? string.Empty;
                    if (ShouldExcludeVehicleCollisionChild(gName))
                    {
                        skippedChildren++;
                        continue;
                    }

                    var childMat = (transforms != null && i < transforms.Length)
                        ? ToSysMatrix(transforms[i])
                        : Matrix4x4.Identity;
                    CollectRecursive(childBound, childMat * Matrix4x4.CreateScale(config.ScaleFactor), set);
                }

                col = ToColModel(set, Matrix4x4.Identity, name, SurfaceMapper.FromConfig(config, warnings), warnings);
                if (skippedChildren > 0)
                    warnings?.Add($"Excluded {skippedChildren} wheel/door/glass collision child(ren) from vehicle COL3 for clean doorway & suspension clearance.");

                if (col.Spheres.Count == 0 && col.Boxes.Count == 0 && col.Faces.Count == 0)
                    col = null;
            }
            else if (rootBounds != null)
            {
                col = Convert(rootBounds, visualProxy, name, config, warnings);
            }

            return FitVehicleCollision(col, vehicleBounds, visualProxy, name, warnings, recessDoorways);
        }

        private static bool ShouldExcludeVehicleCollisionChild(string groupName)
        {
            if (string.IsNullOrWhiteSpace(groupName)) return false;
            string s = groupName.Trim().ToLowerInvariant();
            return s.Contains("wheel") ||
                   s.Contains("hub") ||
                   s.Contains("door") ||
                   s.Contains("window") ||
                   s.Contains("windscreen");
        }

        public static ColModelData FitVehicleCollision(
            ColModelData col,
            BoundingBox3 vehicleBounds,
            MeshData visualProxy,
            string name,
            List<string> warnings = null,
            bool recessDoorways = true)
        {
            if (vehicleBounds == null || visualProxy == null || visualProxy.Vertices.Count == 0)
                return col;

            const float tol = 0.25f;
            var minAllowed = vehicleBounds.Min - new Vector3(tol);
            var maxAllowed = vehicleBounds.Max + new Vector3(tol);
            var vSize = vehicleBounds.Size;

            if (col != null)
            {
                int removed = 0;
                for (int i = col.Spheres.Count - 1; i >= 0; i--)
                {
                    var s = col.Spheres[i];
                    var sMin = s.Center - new Vector3(s.Radius);
                    var sMax = s.Center + new Vector3(s.Radius);
                    if (sMin.X < minAllowed.X || sMin.Y < minAllowed.Y || sMin.Z < minAllowed.Z ||
                        sMax.X > maxAllowed.X || sMax.Y > maxAllowed.Y || sMax.Z > maxAllowed.Z)
                    {
                        col.Spheres.RemoveAt(i);
                        removed++;
                    }
                }

                for (int i = col.Boxes.Count - 1; i >= 0; i--)
                {
                    var b = col.Boxes[i];
                    var bSize = b.Max - b.Min;
                    bool isMonolithicShoebox =
                        bSize.X > vSize.X * 0.72f &&
                        bSize.Y > vSize.Y * 0.72f &&
                        bSize.Z > vSize.Z * 0.72f;
                    bool outOfRange =
                        bSize.X > vSize.X + 0.50f || bSize.Y > vSize.Y + 0.50f || bSize.Z > vSize.Z + 0.50f ||
                        b.Max.X < minAllowed.X || b.Min.X > maxAllowed.X ||
                        b.Max.Y < minAllowed.Y || b.Min.Y > maxAllowed.Y ||
                        b.Max.Z < minAllowed.Z || b.Min.Z > maxAllowed.Z;

                    if (isMonolithicShoebox || outOfRange)
                    {
                        col.Boxes.RemoveAt(i);
                        removed++;
                    }
                    else
                    {
                        b.Min = Vector3.Max(b.Min, minAllowed);
                        b.Max = Vector3.Min(b.Max, maxAllowed);
                    }
                }

                if (col.Faces.Count > 0 && col.Vertices.Count > 0)
                {
                    var keepFaces = new List<ColFace>(col.Faces.Count);
                    foreach (var f in col.Faces)
                    {
                        var va = col.Vertices[f.A];
                        var vb = col.Vertices[f.B];
                        var vc = col.Vertices[f.C];
                        bool outOfBounds =
                            IsOutside(va, minAllowed, maxAllowed) ||
                            IsOutside(vb, minAllowed, maxAllowed) ||
                            IsOutside(vc, minAllowed, maxAllowed);
                        if (outOfBounds)
                            removed++;
                        else
                            keepFaces.Add(f);
                    }
                    if (keepFaces.Count < col.Faces.Count)
                    {
                        col.Faces.Clear();
                        col.Faces.AddRange(keepFaces);
                        CompactUnusedVertices(col);
                    }
                }

                if (removed > 0)
                    warnings?.Add($"Trimmed {removed} oversized/outlier vehicle collision element(s) to match body bounds.");

                // Recess side doorways & raise ground sill clearance so ped entry from ground never snags on side steps/doors.
                // Stock SA vehicles do not do this (their spheres cover the doors); off when the SA sphere layout is built.
                if (recessDoorways)
                {
                float doorMaxX = Math.Max(0.45f, vSize.X * 0.37f);
                float doorMinY = vehicleBounds.Min.Y + vSize.Y * 0.14f;
                float doorMaxY = vehicleBounds.Max.Y - vSize.Y * 0.24f;
                float minBodyZ = vehicleBounds.Min.Z + Math.Max(0.24f, vSize.Z * 0.18f);

                for (int i = 0; i < col.Boxes.Count; i++)
                {
                    var b = col.Boxes[i];
                    if (b.Max.Y >= doorMinY && b.Min.Y <= doorMaxY)
                    {
                        b.Min = new Vector3(Math.Max(b.Min.X, -doorMaxX), b.Min.Y, Math.Max(b.Min.Z, minBodyZ));
                        b.Max = new Vector3(Math.Min(b.Max.X, doorMaxX), b.Max.Y, b.Max.Z);
                    }
                    else
                    {
                        b.Min = new Vector3(b.Min.X, b.Min.Y, Math.Max(b.Min.Z, minBodyZ));
                    }
                }
                for (int i = 0; i < col.Vertices.Count; i++)
                {
                    var v = col.Vertices[i];
                    if (v.Y >= doorMinY && v.Y <= doorMaxY)
                    {
                        float cx = Math.Max(-doorMaxX, Math.Min(doorMaxX, v.X));
                        v = new Vector3(cx, v.Y, Math.Max(v.Z, minBodyZ));
                    }
                    else if (v.Z < minBodyZ)
                    {
                        v = new Vector3(v.X, v.Y, minBodyZ);
                    }
                    col.Vertices[i] = v;
                }
                }

                FinalizeBounds(col);
                bool hasPrimitives = col.Spheres.Count > 0 || col.Boxes.Count > 0 || col.Faces.Count > 0;
                var cSize = col.Bounds.Size;
                bool fitsCleanly = hasPrimitives &&
                    cSize.X <= vSize.X + 0.50f &&
                    cSize.Y <= vSize.Y + 0.50f &&
                    cSize.Z <= vSize.Z + 0.50f;

                if (fitsCleanly)
                    return col;
            }

            warnings?.Add("Source vehicle collision exceeded visual bounds or was empty; built stepped body/cabin COL3.");
            return BuildSteppedVehicleBoxFallback(vehicleBounds, name);
        }

        private static ColModelData BuildSteppedVehicleBoxFallback(BoundingBox3 bb, string name)
        {
            var col = new ColModelData { Name = TruncateColName(name) };
            var s = bb.Size;
            float beltZ = bb.Min.Z + Math.Max(0.35f, s.Z * 0.52f);
            float lowerMinZ = bb.Min.Z + Math.Min(0.18f, s.Z * 0.12f);

            // Lower chassis sill/hood/boot box (keeps wheel underside & upper hood profile clean)
            col.Boxes.Add(new ColBox
            {
                Min = new Vector3(bb.Min.X + 0.04f, bb.Min.Y + 0.04f, lowerMinZ),
                Max = new Vector3(bb.Max.X - 0.04f, bb.Max.Y - 0.04f, beltZ),
                Surface = ColSurface.Default
            });

            // Recessed cabin roof box (leaves hood open and doorways recessed so player enters smoothly)
            float cabinMinY = bb.Min.Y + s.Y * 0.18f;
            float cabinMaxY = bb.Max.Y - s.Y * 0.28f;
            if (cabinMaxY > cabinMinY + 0.25f && bb.Max.Z > beltZ + 0.10f)
            {
                float insetX = Math.Min(0.22f, s.X * 0.12f);
                col.Boxes.Add(new ColBox
                {
                    Min = new Vector3(bb.Min.X + insetX, cabinMinY, beltZ),
                    Max = new Vector3(bb.Max.X - insetX, cabinMaxY, bb.Max.Z - 0.02f),
                    Surface = ColSurface.Default
                });
            }

            FinalizeBounds(col);
            return col;
        }

        private static bool IsOutside(Vector3 p, Vector3 min, Vector3 max) =>
            p.X < min.X || p.Y < min.Y || p.Z < min.Z || p.X > max.X || p.Y > max.Y || p.Z > max.Z;

        private static void CompactUnusedVertices(ColModelData col)
        {
            if (col.Faces.Count == 0)
            {
                col.Vertices.Clear();
                return;
            }
            var map = new Dictionary<ushort, ushort>();
            var newVerts = new List<Vector3>();
            ushort Remap(ushort oldIdx)
            {
                if (!map.TryGetValue(oldIdx, out ushort next))
                {
                    next = (ushort)newVerts.Count;
                    newVerts.Add(col.Vertices[oldIdx]);
                    map[oldIdx] = next;
                }
                return next;
            }
            for (int i = 0; i < col.Faces.Count; i++)
            {
                var f = col.Faces[i];
                col.Faces[i] = new ColFace
                {
                    A = Remap(f.A),
                    B = Remap(f.B),
                    C = Remap(f.C),
                    Material = f.Material,
                    Light = f.Light
                };
            }
            col.Vertices.Clear();
            col.Vertices.AddRange(newVerts);
        }

        public static void ApplyPivotOffset(ColModelData col, Vector3 offset)
        {
            if (col == null || offset.LengthSquared() <= 1e-8f) return;
            foreach (var s in col.Spheres)
                s.Center += offset;
            foreach (var b in col.Boxes)
            {
                b.Min += offset;
                b.Max += offset;
            }
            for (int i = 0; i < col.Vertices.Count; i++)
                col.Vertices[i] = ClampColCoord(col.Vertices[i] + offset);
            FinalizeBounds(col);
        }

        public static ColModelData ConvertFromBounds(
            Bounds bounds,
            string name,
            float scaleFactor,
            List<string> warnings = null,
            SurfaceMapper surfaces = null)
        {
            var set = CollectPrimitives(bounds, Matrix4x4.CreateScale(scaleFactor));
            return ToColModel(set, Matrix4x4.Identity, name, surfaces, warnings);
        }

        /// <summary>All primitives of a bound tree (composite children with their transforms), transformed by <paramref name="root"/>, unclamped.</summary>
        public static ColPrimitiveSet CollectPrimitives(Bounds bounds, Matrix4x4 root)
        {
            var set = new ColPrimitiveSet();
            CollectRecursive(bounds, root, set);
            return set;
        }

        public static ColModelData BuildBoxFallback(MeshData mesh, string name)
        {
            var bb = BoundingBox3.FromVertices(mesh.Vertices);
            var col = new ColModelData { Name = TruncateColName(name) };
            // Avoid zero-thickness box on planar props
            var min = bb.Min;
            var max = bb.Max;
            if (max.X - min.X < 0.02f) { min.X -= 0.01f; max.X += 0.01f; }
            if (max.Y - min.Y < 0.02f) { min.Y -= 0.01f; max.Y += 0.01f; }
            if (max.Z - min.Z < 0.02f) { min.Z -= 0.01f; max.Z += 0.01f; }

            col.Boxes.Add(new ColBox { Min = min, Max = max, Surface = ColSurface.Default });
            FinalizeBounds(col);
            return col;
        }

        public static ColModelData BuildConvexHullFallback(MeshData mesh, string name)
        {
            var col = new ColModelData { Name = TruncateColName(name) };
            var pts = new List<Vector3>(mesh.Vertices.Count);
            for (int i = 0; i < mesh.Vertices.Count; i++)
                pts.Add(mesh.Vertices[i].Position);

            var hull = ComputeSimpleConvexHull(pts);
            if (hull.Vertices.Count >= 4 && hull.Faces.Count >= 4)
            {
                col.Vertices.AddRange(hull.Vertices);
                col.Faces.AddRange(hull.Faces);
                FinalizeBounds(col);
                return col;
            }
            return BuildBoxFallback(mesh, name);
        }

        private static void CollectRecursive(Bounds b, Matrix4x4 m, ColPrimitiveSet set)
        {
            if (b == null) return;

            if (b is BoundComposite comp && comp.Children?.data_items != null)
            {
                var transforms = comp.ChildrenTransformation1 ?? comp.ChildrenTransformation2;
                for (int i = 0; i < comp.Children.data_items.Length; i++)
                {
                    var child = comp.Children.data_items[i];
                    if (child == null) continue;
                    var childMat = (transforms != null && i < transforms.Length)
                        ? ToSysMatrix(transforms[i])
                        : Matrix4x4.Identity;
                    CollectRecursive(child, childMat * m, set);
                }
                return;
            }

            byte primType = b.MaterialIndex;

            if (b is BoundSphere bs)
            {
                var c = Vector3.Transform(ToSysVec3(bs.SphereCenter), m);
                float r = bs.SphereRadius * ExtractUniformScale(m);
                if (r > 1e-4f)
                    set.Spheres.Add(new ColSphereP { Center = c, Radius = r, GtaType = primType });
                return;
            }

            if (b is BoundBox bb)
            {
                var min = ToSysVec3(bb.BoxMin);
                var max = ToSysVec3(bb.BoxMax);
                if (IsAxisAligned(m))
                {
                    var tMin = Vector3.Transform(min, m);
                    var tMax = Vector3.Transform(max, m);
                    set.Boxes.Add(new ColBoxP { Min = Vector3.Min(tMin, tMax), Max = Vector3.Max(tMin, tMax), GtaType = primType });
                }
                else
                {
                    var corners = new Vector3[8];
                    for (int i = 0; i < 8; i++)
                        corners[i] = Vector3.Transform(new Vector3((i & 4) != 0 ? max.X : min.X, (i & 2) != 0 ? max.Y : min.Y, (i & 1) != 0 ? max.Z : min.Z), m);
                    AppendBoxTriangles(set, corners, primType);
                }
                return;
            }

            if (b is BoundCapsule bcap)
            {
                float extentY = Math.Max(0f, bcap.SphereRadius - bcap.Margin);
                var pA = Vector3.Transform(ToSysVec3(bcap.SphereCenter) - new Vector3(0, extentY, 0), m);
                var pB = Vector3.Transform(ToSysVec3(bcap.SphereCenter) + new Vector3(0, extentY, 0), m);
                float r = Math.Max(0.02f, bcap.Margin * ExtractUniformScale(m));
                set.Spheres.Add(new ColSphereP { Center = pA, Radius = r, GtaType = primType });
                set.Spheres.Add(new ColSphereP { Center = pB, Radius = r, GtaType = primType });
                AppendCylinderMesh(pA, pB, r, 8, set, primType);
                return;
            }

            if (b is BoundCylinder bcyl)
            {
                var ext = ToSysVec3(bcyl.BoxMax) - ToSysVec3(bcyl.BoxMin);
                float halfH = Math.Abs(ext.Y) * 0.5f;
                float r = Math.Max(0.02f, Math.Max(Math.Abs(ext.X), Math.Abs(ext.Z)) * 0.5f * ExtractUniformScale(m));
                var center = ToSysVec3(bcyl.SphereCenter);
                var pA = Vector3.Transform(center - new Vector3(0, halfH, 0), m);
                var pB = Vector3.Transform(center + new Vector3(0, halfH, 0), m);
                AppendCylinderMesh(pA, pB, r, 10, set, primType);
                return;
            }

            if (b is BoundGeometry bg && bg.Polygons != null)
            {
                Vector3 GetLocalVert(int idx, SharpDX.Vector3 fallbackTransformed)
                {
                    if (bg.Vertices != null && idx >= 0 && idx < bg.Vertices.Length)
                        return ToSysVec3(bg.GetVertex(idx) + bg.CenterGeom);
                    return ToSysVec3(fallbackTransformed);
                }
                // A polygon's MaterialIndex is a row of the bound's own material palette; the palette entry holds
                // the GTA V material type.
                byte TypeOf(int paletteIndex) =>
                    bg.Materials != null && paletteIndex >= 0 && paletteIndex < bg.Materials.Length ? bg.Materials[paletteIndex].Type.Index : ColPrim.UnknownType;
                float uni = ExtractUniformScale(m);

                foreach (var poly in bg.Polygons)
                {
                    if (poly == null) continue;
                    byte type = TypeOf(poly.MaterialIndex);
                    switch (poly)
                    {
                        case BoundPolygonTriangle ptri:
                            set.AddTriangle(
                                Vector3.Transform(GetLocalVert(ptri.vertIndex1, ptri.Vertex1), m),
                                Vector3.Transform(GetLocalVert(ptri.vertIndex2, ptri.Vertex2), m),
                                Vector3.Transform(GetLocalVert(ptri.vertIndex3, ptri.Vertex3), m), type);
                            break;
                        case BoundPolygonSphere psph:
                        {
                            var c = Vector3.Transform(GetLocalVert(psph.sphereIndex, psph.Position), m);
                            float r = psph.sphereRadius * uni;
                            if (r > 1e-4f) set.Spheres.Add(new ColSphereP { Center = c, Radius = r, GtaType = type });
                            break;
                        }
                        case BoundPolygonBox pbox:
                        {
                            var p1 = GetLocalVert(pbox.boxIndex1, pbox.Vertex1);
                            var p2 = GetLocalVert(pbox.boxIndex2, pbox.Vertex2);
                            var p3 = GetLocalVert(pbox.boxIndex3, pbox.Vertex3);
                            var p4 = GetLocalVert(pbox.boxIndex4, pbox.Vertex4);
                            var a1 = ((p3 + p4) - (p1 + p2)) * 0.5f;
                            var a2 = p3 - (p1 + a1);
                            var a3 = p4 - (p1 + a1);
                            var corners = GetBoxCorners(p1, a1, a2, a3, m, 1f);
                            if (IsAxisAligned(m) && IsEdgeAxisAligned(a1) && IsEdgeAxisAligned(a2) && IsEdgeAxisAligned(a3))
                            {
                                var min = corners[0]; var max = corners[0];
                                for (int k = 1; k < 8; k++) { min = Vector3.Min(min, corners[k]); max = Vector3.Max(max, corners[k]); }
                                set.Boxes.Add(new ColBoxP { Min = min, Max = max, GtaType = type });
                            }
                            else
                            {
                                AppendBoxTriangles(set, corners, type);
                            }
                            break;
                        }
                        case BoundPolygonCapsule pcap:
                        {
                            var v1 = Vector3.Transform(GetLocalVert(pcap.capsuleIndex1, pcap.Vertex1), m);
                            var v2 = Vector3.Transform(GetLocalVert(pcap.capsuleIndex2, pcap.Vertex2), m);
                            float r = Math.Max(0.02f, pcap.capsuleRadius * uni);
                            set.Spheres.Add(new ColSphereP { Center = v1, Radius = r, GtaType = type });
                            set.Spheres.Add(new ColSphereP { Center = v2, Radius = r, GtaType = type });
                            AppendCylinderMesh(v1, v2, r, 8, set, type);
                            break;
                        }
                        case BoundPolygonCylinder pcyl:
                        {
                            var v1 = Vector3.Transform(GetLocalVert(pcyl.cylinderIndex1, pcyl.Vertex1), m);
                            var v2 = Vector3.Transform(GetLocalVert(pcyl.cylinderIndex2, pcyl.Vertex2), m);
                            float r = Math.Max(0.02f, pcyl.cylinderRadius * uni);
                            AppendCylinderMesh(v1, v2, r, 10, set, type);
                            break;
                        }
                    }
                }
            }
        }

        private static Vector3[] GetBoxCorners(Vector3 p1, Vector3 a1, Vector3 a2, Vector3 a3, Matrix4x4 m, float scale)
        {
            var corners = new Vector3[8];
            int idx = 0;
            for (int i = 0; i < 2; i++)
                for (int j = 0; j < 2; j++)
                    for (int k = 0; k < 2; k++)
                    {
                        var p = p1 + a1 * i + a2 * j + a3 * k;
                        corners[idx++] = Vector3.Transform(p, m) * scale;
                    }
            return corners;
        }

        private static readonly int[][] BoxQuads =
        {
            // Indices of the corners: bit2 = x, bit1 = y, bit0 = z
            new[] { 0, 2, 3, 1 }, // -X
            new[] { 4, 5, 7, 6 }, // +X
            new[] { 0, 1, 5, 4 }, // -Y
            new[] { 2, 6, 7, 3 }, // +Y
            new[] { 0, 4, 6, 2 }, // -Z
            new[] { 1, 3, 7, 5 }  // +Z
        };

        private static void AppendBoxTriangles(ColPrimitiveSet set, Vector3[] c, byte type)
        {
            foreach (var q in BoxQuads)
            {
                set.AddTriangle(c[q[0]], c[q[1]], c[q[2]], type);
                set.AddTriangle(c[q[0]], c[q[2]], c[q[3]], type);
            }
        }

        private static void AppendCylinderMesh(Vector3 pA, Vector3 pB, float radius, int sides, ColPrimitiveSet set, byte type)
        {
            var axis = pB - pA;
            if (axis.LengthSquared() < 1e-6f) return;
            var dir = Vector3.Normalize(axis);
            var up = Math.Abs(Vector3.Dot(dir, Vector3.UnitZ)) < 0.9f ? Vector3.UnitZ : Vector3.UnitX;
            var u = Vector3.Normalize(Vector3.Cross(dir, up));
            var v = Vector3.Cross(dir, u);

            var ringA = new Vector3[sides];
            var ringB = new Vector3[sides];
            for (int i = 0; i < sides; i++)
            {
                double ang = (2.0 * Math.PI * i) / sides;
                var offset = (u * (float)Math.Cos(ang) + v * (float)Math.Sin(ang)) * radius;
                ringA[i] = pA + offset;
                ringB[i] = pB + offset;
            }

            for (int i = 0; i < sides; i++)
            {
                int next = (i + 1) % sides;
                set.AddTriangle(ringA[i], ringA[next], ringB[next], type);
                set.AddTriangle(ringA[i], ringB[next], ringB[i], type);
                set.AddTriangle(pA, ringA[next], ringA[i], type);
                set.AddTriangle(pB, ringB[i], ringB[next], type);
            }
        }

        /// <summary>
        /// Moves the primitives by <paramref name="toLocal"/> and quantises them into a COL3 model. Coordinates outside
        /// +-255.9 m are clamped and counted; faces past the 65535 vertex/face limit are dropped and counted.
        /// </summary>
        public static ColModelData ToColModel(ColPrimitiveSet set, Matrix4x4 toLocal, string name, SurfaceMapper surfaces, List<string> warnings, ColModelData into = null)
        {
            var col = into ?? new ColModelData { Name = TruncateColName(name) };
            var vertCache = new Dictionary<ulong, ushort>();
            for (int i = 0; i < col.Vertices.Count; i++)
                vertCache[QuantKey(col.Vertices[i])] = (ushort)i;
            float uni = ExtractUniformScale(toLocal);
            int clamped = 0, dropped = 0;
            bool Out(Vector3 p) => Math.Abs(p.X) > Col3Limit || Math.Abs(p.Y) > Col3Limit || Math.Abs(p.Z) > Col3Limit;
            byte Surf(byte t) => surfaces != null ? surfaces.Map(t) : (byte)0;

            foreach (var s in set.Spheres)
            {
                var c = Vector3.Transform(s.Center, toLocal);
                if (Out(c)) clamped++;
                col.Spheres.Add(new ColSphere { Center = ClampColCoord(c), Radius = s.Radius * uni, Surface = new ColSurface { Material = Surf(s.GtaType) } });
            }
            foreach (var b in set.Boxes)
            {
                var a = Vector3.Transform(b.Min, toLocal); var c = Vector3.Transform(b.Max, toLocal);
                if (Out(a) || Out(c)) clamped++;
                col.Boxes.Add(new ColBox { Min = ClampColCoord(Vector3.Min(a, c)), Max = ClampColCoord(Vector3.Max(a, c)), Surface = new ColSurface { Material = Surf(b.GtaType) } });
            }
            foreach (var t in set.Triangles)
            {
                var a = Vector3.Transform(t.A, toLocal); var b = Vector3.Transform(t.B, toLocal); var c = Vector3.Transform(t.C, toLocal);
                if (Out(a) || Out(b) || Out(c)) clamped++;
                if (!AddTriangle(col, vertCache, a, b, c, Surf(t.GtaType))) dropped++;
            }
            if (clamped > 0)
                warnings?.Add($"Collision '{col.Name}': {clamped} primitive(s) lie outside the COL3 range (+-{Col3Limit} m from the pivot) and were clamped.");
            if (dropped > 0)
                warnings?.Add($"Collision '{col.Name}': COL3 limit of 65535 vertices/faces reached; {dropped} triangle(s) dropped.");
            FinalizeBounds(col);
            return col;
        }

        private const float Col3Limit = 255.9f;

        private static ulong QuantKey(Vector3 clamped)
        {
            short sx = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Math.Round(clamped.X * 128.0)));
            short sy = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Math.Round(clamped.Y * 128.0)));
            short sz = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Math.Round(clamped.Z * 128.0)));
            return ((ulong)(ushort)sx << 32) | ((ulong)(ushort)sy << 16) | (ushort)sz;
        }

        private static bool AddTriangle(ColModelData col, Dictionary<ulong, ushort> vertCache, Vector3 a, Vector3 b, Vector3 c, byte mat)
        {
            if (col.Faces.Count >= 65535) return false;
            if (!TryGetOrAddColVertex(col, vertCache, a, out ushort ia) ||
                !TryGetOrAddColVertex(col, vertCache, b, out ushort ib) ||
                !TryGetOrAddColVertex(col, vertCache, c, out ushort ic))
            {
                return false;
            }
            if (ia == ib || ib == ic || ia == ic) return true; // degenerate after quantization
            col.Faces.Add(new ColFace { A = ia, B = ib, C = ic, Material = mat, Light = 0 });
            return true;
        }

        private static bool TryGetOrAddColVertex(ColModelData col, Dictionary<ulong, ushort> vertCache, Vector3 p, out ushort index)
        {
            var clamped = ClampColCoord(p);
            short sx = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Math.Round(clamped.X * 128.0)));
            short sy = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Math.Round(clamped.Y * 128.0)));
            short sz = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Math.Round(clamped.Z * 128.0)));
            ulong key = ((ulong)(ushort)sx << 32) | ((ulong)(ushort)sy << 16) | (ushort)sz;

            if (vertCache.TryGetValue(key, out index))
                return true;

            if (col.Vertices.Count >= 65535)
            {
                index = 0;
                return false;
            }

            index = (ushort)col.Vertices.Count;
            col.Vertices.Add(clamped);
            vertCache[key] = index;
            return true;
        }

        private static Vector3 ClampColCoord(Vector3 p)
        {
            // COL3 stores vertex coordinates as int16 / 128 -> range [-256, +255.99]
            const float limit = 255.9f;
            return new Vector3(
                Math.Max(-limit, Math.Min(limit, p.X)),
                Math.Max(-limit, Math.Min(limit, p.Y)),
                Math.Max(-limit, Math.Min(limit, p.Z)));
        }

        public static void FinalizeBounds(ColModelData col)
        {
            bool any = false;
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);

            foreach (var s in col.Spheres)
            {
                any = true;
                var r = new Vector3(s.Radius);
                min = Vector3.Min(min, s.Center - r);
                max = Vector3.Max(max, s.Center + r);
            }
            foreach (var b in col.Boxes)
            {
                any = true;
                min = Vector3.Min(min, b.Min);
                max = Vector3.Max(max, b.Max);
            }
            foreach (var v in col.Vertices)
            {
                any = true;
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
            }

            if (!any)
            {
                col.Bounds = new BoundingBox3 { Min = Vector3.Zero, Max = Vector3.Zero };
                col.BoundingRadius = 0f;
                return;
            }

            col.Bounds = new BoundingBox3 { Min = min, Max = max };
            col.BoundingRadius = (max - min).Length() * 0.5f;
        }

        private static (List<Vector3> Vertices, List<ColFace> Faces) ComputeSimpleConvexHull(List<Vector3> points)
        {
            // Gift-wrapping / extreme-direction 26-axis convex hull sampling -> fast, watertight, low-poly for collision
            var dirs = new List<Vector3>(26);
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                        if (x != 0 || y != 0 || z != 0)
                            dirs.Add(Vector3.Normalize(new Vector3(x, y, z)));

            var unique = new List<Vector3>();
            foreach (var d in dirs)
            {
                float bestDot = float.MinValue;
                Vector3 bestPt = points[0];
                for (int i = 0; i < points.Count; i++)
                {
                    float dot = Vector3.Dot(points[i], d);
                    if (dot > bestDot)
                    {
                        bestDot = dot;
                        bestPt = points[i];
                    }
                }
                if (!unique.Exists(u => (u - bestPt).LengthSquared() < 1e-6f))
                    unique.Add(ClampColCoord(bestPt));
            }

            if (unique.Count < 4)
                return (new List<Vector3>(), new List<ColFace>());

            // Incremental convex hull over unique extreme points
            var faces = BuildIncrementalHull3D(unique);
            return (unique, faces);
        }

        private static List<ColFace> BuildIncrementalHull3D(List<Vector3> pts)
        {
            // Simple O(n^4) gift-wrapping/visibility on <= 26 extreme points (runs in < 1ms)
            var result = new List<ColFace>();
            int n = pts.Count;
            var center = Vector3.Zero;
            for (int i = 0; i < n; i++) center += pts[i];
            center /= n;

            var seenFaces = new HashSet<long>();
            for (int i = 0; i < n; i++)
            {
                for (int j = i + 1; j < n; j++)
                {
                    for (int k = j + 1; k < n; k++)
                    {
                        var norm = Vector3.Cross(pts[j] - pts[i], pts[k] - pts[i]);
                        if (norm.LengthSquared() < 1e-10f) continue;
                        norm = Vector3.Normalize(norm);
                        float d = Vector3.Dot(norm, pts[i]);

                        bool allPos = true;
                        bool allNeg = true;
                        for (int m = 0; m < n; m++)
                        {
                            if (m == i || m == j || m == k) continue;
                            float side = Vector3.Dot(norm, pts[m]) - d;
                            if (side > 1e-4f) allNeg = false;
                            if (side < -1e-4f) allPos = false;
                            if (!allPos && !allNeg) break;
                        }

                        if (!allPos && !allNeg) continue;

                        long key = ((long)i << 32) | ((long)j << 16) | (uint)k;
                        if (!seenFaces.Add(key)) continue;

                        // Orient outward relative to centroid
                        float cSide = Vector3.Dot(norm, center - pts[i]);
                        if (cSide > 0)
                            result.Add(new ColFace { A = (ushort)i, B = (ushort)k, C = (ushort)j });
                        else
                            result.Add(new ColFace { A = (ushort)i, B = (ushort)j, C = (ushort)k });
                    }
                }
            }
            return result;
        }

        private static Matrix4x4 ToSysMatrix(Matrix4F_s m)
        {
            return new Matrix4x4(
                m.Column1.X, m.Column1.Y, m.Column1.Z, 0f,
                m.Column2.X, m.Column2.Y, m.Column2.Z, 0f,
                m.Column3.X, m.Column3.Y, m.Column3.Z, 0f,
                m.Column4.X, m.Column4.Y, m.Column4.Z, 1f);
        }

        private static bool IsAxisAligned(Matrix4x4 m)
        {
            return IsEdgeAxisAligned(new Vector3(m.M11, m.M12, m.M13)) &&
                   IsEdgeAxisAligned(new Vector3(m.M21, m.M22, m.M23)) &&
                   IsEdgeAxisAligned(new Vector3(m.M31, m.M32, m.M33));
        }

        private static bool IsEdgeAxisAligned(Vector3 v)
        {
            int nonZero = 0;
            if (Math.Abs(v.X) > 1e-3f) nonZero++;
            if (Math.Abs(v.Y) > 1e-3f) nonZero++;
            if (Math.Abs(v.Z) > 1e-3f) nonZero++;
            return nonZero <= 1;
        }

        private static float ExtractUniformScale(Matrix4x4 m)
        {
            float sx = new Vector3(m.M11, m.M12, m.M13).Length();
            float sy = new Vector3(m.M21, m.M22, m.M23).Length();
            float sz = new Vector3(m.M31, m.M32, m.M33).Length();
            float avg = (sx + sy + sz) / 3f;
            return avg > 1e-5f ? avg : 1f;
        }


        private static Vector3 ToSysVec3(SharpDX.Vector3 v) => new Vector3(v.X, v.Y, v.Z);

        internal static string TruncateColName(string name)
        {
            var s = string.IsNullOrWhiteSpace(name) ? "col" : name.Trim();
            return s.Length <= 21 ? s : s.Substring(0, 21);
        }
    }
}
