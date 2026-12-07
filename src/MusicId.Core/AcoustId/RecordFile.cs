using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;

namespace Strongthium.MusicId.AcoustId;

/// <summary>
/// A file of fixed-size records that is memory-mapped for writing and grows as needed: the replay's tables, indexed by
/// AcoustID's own ids. Records never written read as zeros.
/// </summary>
internal sealed unsafe class RecordFile<T> : IDisposable where T : unmanaged
{
    const long Step = 1 << 22;
    readonly string path;
    readonly FileStream file;
    readonly ReaderWriterLockSlim resizing = new();
    MemoryMappedFile? map;
    MemoryMappedViewAccessor? view;
    T* records;

    public RecordFile(string path)
    {
        this.path = path;
        file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        if (file.Length % sizeof(T) != 0) throw new InvalidDataException($"{Path.GetFileName(path)} isn't a whole number of records.");
        Capacity = file.Length / sizeof(T);
        Map();
    }

    /// <summary>How many records the file holds now.</summary>
    public long Capacity { get; private set; }

    void Map()
    {
        if (Capacity == 0) return;
        map = MemoryMappedFile.CreateFromFile(file, null, Capacity * sizeof(T), MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
        view = map.CreateViewAccessor(0, Capacity * sizeof(T), MemoryMappedFileAccess.ReadWrite);
        byte* pointer = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        records = (T*)(pointer + view.PointerOffset);
    }

    void Unmap()
    {
        if (view is not null)
        {
            view.Flush();
            view.SafeMemoryMappedViewHandle.ReleasePointer();
            view.Dispose();
            view = null;
        }
        map?.Dispose();
        map = null;
        records = null;
    }

    /// <summary>Makes room for records up to <paramref name="index"/>. Not safe while other threads use the file:
    /// callers grow it before handing out work.</summary>
    public void EnsureCapacity(long index)
    {
        if (index < Capacity) return;
        resizing.EnterWriteLock();
        try
        {
            if (index < Capacity) return;
            Unmap();
            Capacity = (index / Step + 2) * Step;
            file.SetLength(Capacity * sizeof(T));
            Map();
        }
        finally { resizing.ExitWriteLock(); }
    }

    public ref T this[long index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((ulong)index >= (ulong)Capacity) throw new IndexOutOfRangeException($"{Path.GetFileName(path)} has no record {index}.");
            return ref records[index];
        }
    }

    /// <summary>Held while reading or writing records from several threads, so the file can't be remapped meanwhile.
    /// Don't grow the file while holding it.</summary>
    public Scope Use()
    {
        resizing.EnterReadLock();
        return new Scope(resizing);
    }

    public readonly struct Scope(ReaderWriterLockSlim lockToRelease) : IDisposable
    {
        public void Dispose() => lockToRelease.ExitReadLock();
    }

    /// <summary>Records from <paramref name="start"/>, as a span.</summary>
    public Span<T> Slice(long start, int count)
    {
        if (start < 0 || count < 0 || start + count > Capacity) throw new IndexOutOfRangeException();
        return new Span<T>(records + start, count);
    }

    /// <summary>Writes what has changed to the disk.</summary>
    public void Flush()
    {
        view?.Flush();
        file.Flush(flushToDisk: true);
    }

    public void Dispose()
    {
        Unmap();
        file.Dispose();
        resizing.Dispose();
    }
}
