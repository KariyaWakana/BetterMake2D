using System;
using System.Collections.Generic;
using Rhino.Geometry;

namespace BetterMake2D;

// Source contains the original object and its full instance path. ToView includes placement.
internal sealed record ProjectionObject(GeometryBase Geometry, string Source, Transform ToView)
{
    internal bool Opaque { get; init; } = true;
}

internal readonly record struct SourceFaceId(string Source, int FaceIndex);

internal static class ProjectionPipeline
{
    internal static List<Input> ReadObjects(IReadOnlyList<ProjectionObject> objects, Action checkCancel = null,
        bool compactMeshes = false, V2ClipPlanes viewClips = null)
    {
        var inputs = new List<Input>(objects.Count);
        try
        {
            foreach (var obj in objects)
            {
                checkCancel?.Invoke();
                var input = ReadObject(obj, checkCancel, compactMeshes, viewClips);
                if (input != null) inputs.Add(input);
            }
            return inputs;
        }
        catch
        {
            foreach (var input in inputs)
                input.Dispose();
            throw;
        }
    }

    internal static Input ReadObject(ProjectionObject obj, Action checkCancel = null,
        bool compactMeshes = false, V2ClipPlanes viewClips = null, Action<string> meshProfile = null)
    {
        if (obj.Geometry is Mesh originalMesh)
        {
            if (compactMeshes)
            {
                var packed = new V2NativeMesh(originalMesh, checkCancel, obj.ToView, viewClips, meshProfile);
                return packed.TriangleCount > 0
                    ? new Input(null, obj.Source) { NativeMeshDepth = packed, Opaque = obj.Opaque } : null;
            }
            var mesh = originalMesh.DuplicateMesh();
            if (mesh.Transform(obj.ToView))
                return new Input(null, obj.Source) { NativeMesh = mesh, Opaque = obj.Opaque };
            mesh.Dispose();
            throw new InvalidOperationException($"Could not transform mesh {obj.Source} to the view frame.");
        }
        var copy = obj.Geometry switch
        {
            Brep source => source.DuplicateBrep(),
            Extrusion extrusion => extrusion.ToBrep(true),
            Surface surface => surface.ToBrep(),
            _ => throw new InvalidOperationException($"Unsupported geometry at {obj.Source}: {obj.Geometry.ObjectType}.")
        };
        if (copy == null)
            throw new InvalidOperationException($"Could not read {obj.Source} as a Brep.");
        if (obj.ToView.IsIdentity || copy.Transform(obj.ToView)) return new Input(copy, obj.Source) { Opaque = obj.Opaque };
        copy.Dispose();
        throw new InvalidOperationException($"Could not transform {obj.Source} to the view frame.");
    }
}
