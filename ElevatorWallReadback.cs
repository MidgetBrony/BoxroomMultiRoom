using UnityEngine;
using UnityEngine.Rendering;

namespace BoxroomMultiRoom;

internal static class ElevatorWallReadback
{
    // Keep room-local CPU copies only. Never flip buffer targets or flags on a
    // stock asset. Small readbacks occur once per distinct non-readable wall.
    private static readonly Dictionary<Mesh, Mesh> copies = new();
    private const int MaxBytes = 1 << 20;
    private const MeshUpdateFlags Flags = MeshUpdateFlags.DontRecalculateBounds |
        MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontNotifyMeshUsers;

    internal static Mesh Readable(Mesh source)
    {
        if (source.isReadable) return source;
        if (copies.TryGetValue(source, out var known)) return known;
        if (!SystemInfo.supportsAsyncGPUReadback || copies.Count >= 24)
            throw new NotSupportedException("Cannot read the stock wall on this rendering backend.");
        Mesh output = null;
        try
        {
            output = new Mesh { name = source.name + " (recess working copy)" };
            output.SetVertexBufferParams(source.vertexCount, source.GetVertexAttributes());
            for (int stream = 0; stream < source.vertexBufferCount; stream++)
            {
                int stride = source.GetVertexBufferStride(stream);
                int size = checked(stride * source.vertexCount);
                if (stride != output.GetVertexBufferStride(stream) || size <= 0 || size > MaxBytes)
                    throw new InvalidDataException("Unexpected wall vertex layout.");
                using var gpu = source.GetVertexBuffer(stream);
                if (gpu == null || !gpu.IsValid()) throw new InvalidDataException("Missing wall vertex buffer.");
                var request = AsyncGPUReadback.Request(gpu, size, 0);
                request.WaitForCompletion();
                if (request.hasError || request.GetData<byte>().Length != size)
                    throw new InvalidDataException("Incomplete wall vertex readback.");
                output.SetVertexBufferData(request.GetData<byte>(), 0, 0, size, stream, Flags);
            }
            int count = 0;
            for (int sub = 0; sub < source.subMeshCount; sub++)
            {
                var part = source.GetSubMesh(sub);
                count = Math.Max(count, checked(part.indexStart + part.indexCount));
            }
            int indexSize = source.indexFormat == IndexFormat.UInt16 ? 2 : 4;
            // Some drivers require a multiple of four bytes. Read the full
            // allocation, then consume exactly the indices referenced by the mesh.
            using (var gpu = source.GetIndexBuffer())
            {
                if (gpu == null || !gpu.IsValid() || count <= 0 || checked(gpu.count * gpu.stride) > MaxBytes)
                    throw new InvalidDataException("Invalid wall index buffer.");
                var request = AsyncGPUReadback.Request(gpu);
                request.WaitForCompletion();
                if (request.hasError || request.GetData<byte>().Length < count * indexSize)
                    throw new InvalidDataException("Incomplete wall index readback.");
                output.SetIndexBufferParams(count, source.indexFormat);
                if (indexSize == 2) output.SetIndexBufferData(request.GetData<ushort>(), 0, 0, count, Flags);
                else output.SetIndexBufferData(request.GetData<uint>(), 0, 0, count, Flags);
            }
            output.subMeshCount = source.subMeshCount;
            for (int i=0;i<source.subMeshCount;i++) output.SetSubMesh(i, source.GetSubMesh(i), Flags);
            output.bounds = source.bounds;
            copies.Add(source, output);
            return output;
        }
        catch
        {
            if (output != null) UnityEngine.Object.Destroy(output);
            throw;
        }
    }

    internal static void Clear()
    {
        foreach (var copy in copies.Values) if (copy != null) UnityEngine.Object.Destroy(copy);
        copies.Clear();
    }
}
