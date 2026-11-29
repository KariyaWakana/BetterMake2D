using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;

namespace BetterMake2D;

internal sealed record DesktopSceneIndex(int Parts, double[] Bounds, int Rejected, long? BrepBytes = null)
{
    internal const string Name = "scene-index.json";
    internal static string PartName(int part) => FormattableString.Invariant($"scene-{part:D6}.3dm");
    internal BoundingBox Extent => new(Bounds[0], Bounds[1], Bounds[2], Bounds[3], Bounds[4], Bounds[5]);
}

internal static class DesktopSceneStorage
{
    internal static long ArchiveBudget()
    {
        var memory = GC.GetGCMemoryInfo();
        long available = memory.HighMemoryLoadThresholdBytes - memory.MemoryLoadBytes;
        return Math.Clamp(available / 24, 16L << 20, 96L << 20);
    }

    internal static void Write(File3dm archive, string file)
    {
        var options = new File3dmWriteOptions { Version = 8 };
        options.EnableRenderMeshes(ObjectType.Brep | ObjectType.Extrusion, true);
        if (!archive.Write(file, options)) throw new IOException("Could not save scene snapshot: " + file);
    }

    internal static void WriteIndex(string folder, int parts, BoundingBox box, int rejected, long brepBytes)
    {
        var min = box.Min;
        var max = box.Max;
        var index = new DesktopSceneIndex(parts, new[] { min.X, min.Y, min.Z, max.X, max.Y, max.Z }, rejected, brepBytes);
        File.WriteAllText(Path.Combine(folder, DesktopSceneIndex.Name), JsonSerializer.Serialize(index));
    }

    internal static void Sample(Action<string> log, string phase)
    {
        if (log == null) return;
        using var process = Process.GetCurrentProcess();
        log(FormattableString.Invariant($"Intake {phase}: working {process.WorkingSet64 / 1048576.0:F1} MiB, peak working {process.PeakWorkingSet64 / 1048576.0:F1} MiB, private {process.PrivateMemorySize64 / 1048576.0:F1} MiB, managed {GC.GetTotalMemory(false) / 1048576.0:F1} MiB."));
    }
}

internal sealed class DesktopOutputBounds : IDisposable
{
    private readonly IProjectionCamera camera;
    private readonly double tolerance;
    private readonly RTree targets = new();
    private readonly List<double> farDepths = new();
    private bool unbounded;

    internal DesktopOutputBounds(IProjectionCamera camera, double tolerance)
    {
        this.camera = camera;
        this.tolerance = tolerance;
    }

    internal void Add(BoundingBox box)
    {
        var rect = Guarded(box);
        if (rect is not Rect bounds || !targets.Insert(bounds.Box, farDepths.Count))
        {
            unbounded = true;
            return;
        }
        farDepths.Add(box.Min.Z);
    }

    internal bool CouldOcclude(BoundingBox box)
    {
        if (unbounded || Guarded(box) is not Rect bounds) return true;
        bool relevant = false;
        targets.Search(bounds.Box, (_, hit) =>
        {
            if (box.Max.Z < farDepths[hit.Id] - tolerance) return;
            relevant = true;
            hit.Cancel = true;
        });
        return relevant;
    }

    private Rect? Guarded(BoundingBox box)
    {
        if (!box.IsValid) return null;
        var guard = camera.ScreenMargin(box, tolerance);
        var rect = camera.Bounds(box).Grow(guard);
        return double.IsFinite(guard) && rect.Box.IsValid && rect.HasArea ? rect : null;
    }

    public void Dispose() => targets.Dispose();
}
