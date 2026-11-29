using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Rhino.FileIO;
using Rhino.Geometry;
using Rhino.Runtime;

namespace BetterMake2D;

internal sealed class V2BrepStore : IDisposable
{
    internal const long DefaultThreshold = 1024L << 20;
    internal const long DefaultCacheBudget = 256L << 20;
    private readonly record struct Record(long Offset, int Length);
    internal readonly record struct Address(V2BrepStore Store, int Source);
    internal readonly record struct CacheKey(int Source, int Thread);
    internal sealed class Entry(Brep brep, long charge)
    {
        internal readonly Brep Shape = brep;
        internal readonly long Charge = charge;
        internal int Pins;
        internal LinkedListNode<CacheKey> Link;
    }

    private readonly List<Record> records = new();
    private readonly Dictionary<CacheKey, Entry> cache = new();
    private readonly LinkedList<CacheKey> lru = new();
    private readonly FileStream file;
    private readonly object gate = new();
    private readonly long budget;
    private long offset, cachedBytes, peakCached, hits, reads, readTicks, writeTicks, evictions;
    private bool disposed;

    internal V2BrepStore(string path, long budget = DefaultCacheBudget)
    {
        if (budget < 0) throw new ArgumentOutOfRangeException(nameof(budget));
        this.budget = budget;
        file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read,
            1, FileOptions.RandomAccess | FileOptions.DeleteOnClose);
    }

    internal Address Add(Brep shape)
    {
        var began = Stopwatch.GetTimestamp();
        byte[] bytes = Encoding.UTF8.GetBytes(shape.ToJSON(new SerializationOptions
        {
            RhinoVersion = 8, WriteUserData = true, WriteRenderMeshes = true, WriteAnalysisMeshes = true
        }));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            RandomAccess.Write(file.SafeFileHandle, bytes, offset);
            int id = records.Count;
            records.Add(new Record(offset, bytes.Length));
            offset += bytes.Length;
            writeTicks += Stopwatch.GetTimestamp() - began;
            return new Address(this, id);
        }
    }

    internal Lease Rent(int source)
    {
        var key = new CacheKey(source, Environment.CurrentManagedThreadId);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (cache.TryGetValue(key, out var hit))
            {
                hits++;
                hit.Pins++;
                lru.Remove(hit.Link);
                lru.AddFirst(hit.Link);
                return new Lease(this, hit);
            }
        }
        var began = Stopwatch.GetTimestamp();
        var record = records[source];
        byte[] bytes = ArrayPool<byte>.Shared.Rent(record.Length);
        Brep shape;
        try
        {
            int count = 0;
            while (count < record.Length)
            {
                int read = RandomAccess.Read(file.SafeFileHandle,
                    bytes.AsSpan(count, record.Length - count), record.Offset + count);
                if (read == 0) throw new EndOfStreamException("Incomplete Brep store record.");
                count += read;
            }
            var geometry = CommonObject.FromJSON(Encoding.UTF8.GetString(bytes, 0, record.Length));
            if (geometry is not Brep brep)
            {
                geometry?.Dispose();
                throw new InvalidDataException($"Invalid Brep store record {source}.");
            }
            shape = brep;
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
        var entry = new Entry(shape, Math.Max(4096, checked((long)shape.MemoryEstimate() * 2))) { Pins = 1 };
        lock (gate)
        {
            reads++;
            readTicks += Stopwatch.GetTimestamp() - began;
            if (!disposed && entry.Charge <= budget)
            {
                MakeRoom(entry.Charge);
                if (entry.Charge <= budget - cachedBytes)
                {
                    entry.Link = lru.AddFirst(key);
                    cache.Add(key, entry);
                    cachedBytes += entry.Charge;
                    peakCached = Math.Max(peakCached, cachedBytes);
                }
            }
        }
        return new Lease(this, entry);
    }

    private void MakeRoom(long needed)
    {
        var node = lru.Last;
        while (node != null && needed > budget - cachedBytes)
        {
            var prior = node.Previous;
            var old = cache[node.Value];
            if (old.Pins == 0)
            {
                cachedBytes -= old.Charge;
                lru.Remove(node);
                cache.Remove(node.Value);
                old.Link = null;
                old.Shape.Dispose();
                evictions++;
            }
            node = prior;
        }
    }

    internal string Summary => FormattableString.Invariant(
        $"Brep store: {records.Count} objects, {offset / 1048576.0:F1} MiB on disk; {hits}/{hits + reads} cache hits ({(hits + reads == 0 ? 0 : (double)hits / (hits + reads)):P1}); {reads} reads in {readTicks / (double)Stopwatch.Frequency:F2} s, {writeTicks / (double)Stopwatch.Frequency:F2} s writing, {evictions} evictions, {peakCached / 1048576.0:F1}/{budget / 1048576.0:F1} MiB cache charge.");

    internal (long Hits, long Reads, long Evictions, long Peak) Statistics => (hits, reads, evictions, peakCached);

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            foreach (var entry in cache.Values)
            {
                entry.Link = null;
                if (entry.Pins == 0) entry.Shape.Dispose();
            }
            cache.Clear();
            lru.Clear();
            file.Dispose();
        }
    }

    internal sealed class Lease : IDisposable
    {
        private readonly V2BrepStore owner;
        private Entry entry;
        internal Brep Shape => entry.Shape;

        internal Lease(V2BrepStore owner, Entry entry) => (this.owner, this.entry) = (owner, entry);

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref entry, null);
            if (current == null) return;
            lock (owner.gate)
                if (--current.Pins == 0 && current.Link == null) current.Shape.Dispose();
        }
    }
}

internal readonly struct V2FaceLease(BrepFace face, V2BrepStore.Lease lease = null) : IDisposable
{
    internal BrepFace Face { get; } = face;
    public void Dispose() => lease?.Dispose();
}
