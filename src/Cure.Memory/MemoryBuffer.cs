using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Cure.Memory;

/// <summary>Titik masuk ringkas: <c>using var buffer = MemoryBuffer.Rent(4096);</c></summary>
public static class MemoryBuffer
{
    /// <summary>Menyewa buffer byte dari <see cref="ArrayPool{T}.Shared"/>.</summary>
    /// <param name="length">Panjang logis yang diekspos; bukan kapasitas sewaan.</param>
    /// <param name="clearOnReturn">Bersihkan isi saat dikembalikan. Wajib untuk data sensitif (MEM-004).</param>
    public static MemoryBuffer<byte> Rent(int length, bool clearOnReturn = false) =>
        MemoryBuffer<byte>.Rent(length, clearOnReturn);
}

/// <summary>
/// Buffer sewaan dengan kepemilikan tunggal. Pemiliknya adalah siapa pun yang memegang
/// instans ini dan wajib memanggil <see cref="Dispose()"/> tepat sekali (aman dipanggil ulang).
/// <para>
/// Sengaja berupa kelas, bukan struct: salinan struct akan membuat pengembalian ganda
/// tidak bisa dicegah. Ongkosnya satu alokasi kecil per sewa; karena itu pooling hanya
/// layak untuk buffer yang lebih besar dari ongkos tersebut dan terukur manfaatnya (MEM-006).
/// </para>
/// </summary>
public sealed class MemoryBuffer<T> : MemoryManager<T>
{
    private readonly ArrayPool<T> _pool;
    private readonly bool _clearOnReturn;
    private readonly int _length;
    private T[]? _array;

    private MemoryBuffer(ArrayPool<T> pool, T[] array, int length, bool clearOnReturn)
    {
        _pool = pool;
        _array = array;
        _length = length;
        _clearOnReturn = clearOnReturn;
    }

    public static MemoryBuffer<T> Rent(int length, bool clearOnReturn = false, ArrayPool<T>? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        pool ??= ArrayPool<T>.Shared;
        var array = pool.Rent(length);
        // Isi sewaan bisa berasal dari pemakai sebelumnya; hanya panjang logis yang diekspos.
        return new MemoryBuffer<T>(pool, array, length, clearOnReturn);
    }

    /// <summary>Panjang logis yang diminta saat menyewa.</summary>
    public int Length => _length;

    public bool IsDisposed => Volatile.Read(ref _array) is null;

    /// <summary>Rentang sepanjang <see cref="Length"/>. Melempar setelah buffer dikembalikan (MEM-002).</summary>
    public Span<T> Span => GetSpan();

    public override Span<T> GetSpan() => new(GetArray(), 0, _length);

    /// <summary>
    /// <see cref="Memory{T}"/> yang terikat pada pemilik ini: akses setelah <see cref="Dispose()"/>
    /// melempar <see cref="ObjectDisposedException"/>, bukan membaca memori milik penyewa lain (MEM-005).
    /// </summary>
    public override Memory<T> Memory => CreateMemory(_length);

    public override unsafe MemoryHandle Pin(int elementIndex = 0)
    {
        var array = GetArray();
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)elementIndex, (uint)_length, nameof(elementIndex));
        var handle = GCHandle.Alloc(array, GCHandleType.Pinned);
        void* pointer = (byte*)handle.AddrOfPinnedObject() + (nint)elementIndex * Unsafe.SizeOf<T>();
        return new MemoryHandle(pointer, handle, this);
    }

    public override void Unpin()
    {
        // GCHandle dilepas oleh MemoryHandle.Dispose.
    }

    /// <summary>Mengembalikan buffer ke pool. Hanya panggilan pertama yang berefek (MEM-003).</summary>
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected override void Dispose(bool disposing)
    {
        var array = Interlocked.Exchange(ref _array, null);
        if (array is not null) _pool.Return(array, _clearOnReturn);
    }

    private T[] GetArray()
    {
        var array = Volatile.Read(ref _array);
        ObjectDisposedException.ThrowIf(array is null, this);
        return array;
    }
}
