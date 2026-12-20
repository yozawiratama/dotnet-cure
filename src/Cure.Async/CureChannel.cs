using System.Threading.Channels;

namespace Cure.Async;

/// <summary>
/// Pembantu tipis di atas <see cref="System.Threading.Channels"/>. Tidak menggantikannya:
/// hanya memaksa kapasitas dan perilaku antrean penuh ditulis eksplisit (ASY-009).
/// </summary>
public static class CureChannel
{
    /// <summary>Kanal berbatas. Saat penuh, penulis menunggu (backpressure) kecuali diminta lain.</summary>
    public static Channel<T> CreateBounded<T>(int capacity, BoundedChannelFullMode fullMode = BoundedChannelFullMode.Wait,
        bool singleReader = false, bool singleWriter = false)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity), "Kapasitas harus positif.");
        return Channel.CreateBounded<T>(new BoundedChannelOptions(capacity)
        {
            FullMode = fullMode,
            SingleReader = singleReader,
            SingleWriter = singleWriter,
        });
    }

    /// <summary>Kanal tak berbatas hanya boleh dibuat dengan alasan tertulis.</summary>
    public static Channel<T> CreateUnbounded<T>(string justification)
    {
        if (string.IsNullOrWhiteSpace(justification))
            throw new ArgumentException("Kanal tak berbatas butuh alasan tertulis: jelaskan mengapa produsen tidak bisa melampaui konsumen.", nameof(justification));
        return Channel.CreateUnbounded<T>();
    }
}
