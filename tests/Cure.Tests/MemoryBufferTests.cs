using System.Buffers;
using Cure.Memory;

namespace Cure.Tests;

public class MemoryBufferTests
{
    private sealed class CountingPool : ArrayPool<byte>
    {
        public int Rented, Returned;
        public bool LastClear;
        public byte[]? LastArray;

        public override byte[] Rent(int minimumLength)
        {
            Rented++;
            // Sengaja lebih besar dari permintaan dan berisi sampah, seperti pool sungguhan.
            var array = new byte[Math.Max(minimumLength * 2, 16)];
            Array.Fill(array, (byte)0xEE);
            return LastArray = array;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Returned++;
            LastClear = clearArray;
            if (clearArray) Array.Clear(array);
        }
    }

    [Fact]
    public void Exposes_requested_logical_length_not_rented_capacity()
    {
        var pool = new CountingPool();
        using var buffer = MemoryBuffer<byte>.Rent(100, pool: pool);

        Assert.Equal(100, buffer.Length);
        Assert.Equal(100, buffer.Span.Length);
        Assert.Equal(100, buffer.Memory.Length);
        Assert.True(pool.LastArray!.Length > 100);
    }

    [Fact]
    public void Dispose_returns_exactly_once_even_when_called_repeatedly()
    {
        var pool = new CountingPool();
        var buffer = MemoryBuffer<byte>.Rent(32, pool: pool);

        buffer.Dispose();
        buffer.Dispose();
        ((IDisposable)buffer).Dispose();

        Assert.Equal(1, pool.Rented);
        Assert.Equal(1, pool.Returned);
    }

    [Fact]
    public void Access_after_dispose_is_rejected()
    {
        var buffer = MemoryBuffer.Rent(16);
        var memory = buffer.Memory;
        buffer.Dispose();

        Assert.True(buffer.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => buffer.Span.Length);
        Assert.Throws<ObjectDisposedException>(() => memory.Span.Length);
        Assert.Throws<ObjectDisposedException>(() => buffer.Pin());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Clear_on_return_is_configurable(bool clear)
    {
        var pool = new CountingPool();
        var buffer = MemoryBuffer<byte>.Rent(8, clearOnReturn: clear, pool: pool);
        buffer.Span.Fill(0x7F);
        buffer.Dispose();

        Assert.Equal(clear, pool.LastClear);
        Assert.Equal(clear ? 0 : 0x7F, pool.LastArray![0]);
    }

    [Fact]
    public void Pin_gives_stable_pointer_into_buffer()
    {
        using var buffer = MemoryBuffer.Rent(8);
        buffer.Span[3] = 0x42;

        using var handle = buffer.Memory.Pin();
        unsafe
        {
            Assert.Equal(0x42, ((byte*)handle.Pointer)[3]);
        }
    }

    [Fact]
    public void Negative_length_is_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => MemoryBuffer.Rent(-1));
    }

    [Fact]
    public void Zero_length_is_allowed()
    {
        using var buffer = MemoryBuffer.Rent(0);
        Assert.Equal(0, buffer.Span.Length);
    }
}
