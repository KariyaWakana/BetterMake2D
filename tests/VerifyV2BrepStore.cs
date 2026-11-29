using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace BetterMake2D;

public static class VerifyV2BrepStore
{
    private const double Fit = .001;

    public static string Run()
    {
        string folder = System.Environment.GetEnvironmentVariable("BMA2D_DESKTOP_TEST") ?? Path.GetTempPath();
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, $"store-regression-{Guid.NewGuid():N}.bin");
        using var plane = Brep.CreateFromCornerPoints(new(0, 0, 0), new(12, 0, 0), new(12, 4, 0), new(0, 4, 0), Fit);
        using var first = VerifyV2LazyContact.Ribbon(8);
        using var second = VerifyV2LazyContact.Ribbon(8.75);
        using var solid = Brep.CreateFromBox(new BoundingBox(30, 0, -2, 32, 2, -1));
        using var left = Brep.CreateFromCornerPoints(new(17, 0, 0), new(20, 0, 0), new(20, 4, 0), new(17, 4, 0), Fit);
        using var right = Brep.CreateFromCornerPoints(new(20, 0, 0), new(23, 0, 0), new(23, 4, 0), new(20, 4, 0), Fit);
        using var tangent = Brep.JoinBreps(new[] {left, right}, Fit).Single();
        var meshes = Mesh.CreateFromBrep(solid, MeshingParameters.FastRenderMesh);
        try
        {
            for (int i = 0; i < meshes.Length && i < solid.Faces.Count; i++) solid.Faces[i].SetMesh(MeshType.Render, meshes[i]);
        }
        finally { foreach (var mesh in meshes) mesh.Dispose(); }

        const long budget = 65536;
        using var store = new V2BrepStore(file, budget);
        var camera = new V2ParallelCamera(-120, 8);
        var source = new[] {new Input(plane, "w"), new Input(first, "u"), new Input(second, "v"),
            new Input(tangent, "smooth"), new Input(solid, "solid")};
        using var scratch = new V2Drawing();
        var staged = source.Select(input => V2DrawingSolver.PrepareStoredInput(input, store, camera, Fit,
            V2HiddenMode.None, scratch)).ToArray();
        Require(staged.All(item => item.Brep == null && item.PreparedFaces.All(face => face.Face == null)), "Native face escaped staging");
        var address = staged[^1].PreparedFaces[0].Stored.Value;
        using (var lease = address.Store.Rent(address.Source))
        {
            var loaded = lease.Shape;
            Require(GeometryBase.GeometryEquals(solid, loaded) && loaded.SolidOrientation == solid.SolidOrientation &&
                loaded.Edges.Select(edge => edge.Tolerance).SequenceEqual(solid.Edges.Select(edge => edge.Tolerance)) &&
                loaded.Faces.All(face => face.OrientationIsReversed == solid.Faces[face.FaceIndex].OrientationIsReversed) &&
                loaded.Faces.Count(face => face.GetMesh(MeshType.Render) != null) ==
                    solid.Faces.Count(face => face.GetMesh(MeshType.Render) != null), "The single-object round trip changed topology or render meshes");
            Parallel.For(0, 64, new ParallelOptions {MaxDegreeOfParallelism = 4}, i =>
            {
                var entry = staged[i % staged.Length].PreparedFaces[0];
                using var other = entry.RentFace();
                var box = other.Face.GetBoundingBox(true);
                Require(other.Face.IsValid && box.Min == entry.Box.Min && box.Max == entry.Box.Max,
                    "Parallel rental returned invalid geometry");
            });
            Require(loaded.IsValid && loaded.SolidOrientation == solid.SolidOrientation, "An active lease was evicted");
        }

        using var normal = Draw(source);
        using var disk = Draw(staged);
        Require(normal.Regions.Count > 0 && disk.Regions.Count == normal.Regions.Count &&
            disk.Regions.Zip(normal.Regions).All(pair => pair.First.Brep.IsValid &&
                pair.First.Source == pair.Second.Source && pair.First.FaceIndex == pair.Second.FaceIndex &&
                GeometryBase.GeometryEquals(pair.First.Brep, pair.Second.Brep) &&
                pair.First.Brep.Loops.All(loop => Closed(loop.To3dCurve()))), "The store changed closed regions");
        Require(normal.Curves.Count == disk.Curves.Count && disk.Curves.Zip(normal.Curves).All(pair =>
            pair.First.Source == pair.Second.Source && pair.First.Boundary == pair.Second.Boundary &&
            GeometryBase.GeometryEquals(pair.First.Curve, pair.Second.Curve)), "The store changed restored or shared output curves");
        Require(disk.TangentChains > 0 && disk.TangentChains == normal.TangentChains &&
            disk.LazyContactPasses.Count >= 2 && disk.LazyContactPasses.Count == normal.LazyContactPasses.Count,
            "The stress fixture did not exercise equivalent lazy native contact and tangent output");

        var segments = new List<V2Segment>();
        for (int i = 0; i <= 65; i++)
        {
            double x = i * 12.0 / 65, y = i * 4.0 / 65;
            segments.Add(new(new Point2d(x, 0), new Point2d(x, 4), new V2SourceSpan(i, 0, "Original", 0, 1)));
            segments.Add(new(new Point2d(0, y), new Point2d(12, y), new V2SourceSpan(i + 66, 0, "Original", 0, 1)));
        }
        var plan = V2PlanarArrangement.Build(segments, .00001, null);
        var faces = staged.Take(3).SelectMany(item => item.PreparedFaces).ToArray();
        using var index = new V2DepthIndex(faces, camera, Fit, renderHints: false);
        var expected = plan.Cells.Select(cell =>
        {
            Require(plan.TryInterior(cell, out var point), "No grid witness");
            return index.Classify(point);
        }).ToArray();
        var issues = new List<string>();
        using var pool = new V2DepthPool(index, 4);
        Require(pool.TryClassify(plan, new HashSet<int> {0, 1, 2}, issues, null) && pool.MaxLanes >= 2 &&
            plan.Cells.Select((cell, i) => (cell.Owner, cell.Uncertain) == expected[i]).All(match => match),
            "Parallel depth ownership changed with the store");
        var stats = store.Statistics;
        Require(stats.Hits > 0 && stats.Reads > 0 && stats.Evictions > 0 && stats.Peak <= budget, "No budgeted eviction exercised");
        return $"PASS single-object round trip, sealed trims and render meshes, pinned eviction, {plan.Cells.Length} concurrent depth cells " +
            $"on {pool.MaxLanes} lanes, lazy contact, tangent filters, restored geometry and closed fill equality. {store.Summary}";

        V2Drawing Draw(Input[] inputs) => V2DrawingSolver.Solve(inputs, Fit, .04, projection: camera,
            tangentEdges: true, enableHiZ: false, renderMeshHints: false, spillDuringBoundaryCollection: true);

        static bool Closed(Curve loop)
        {
            using (loop) return loop.IsClosed;
        }
    }

    private static void Require(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }
}
