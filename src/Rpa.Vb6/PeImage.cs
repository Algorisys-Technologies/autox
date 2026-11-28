using System.Buffers.Binary;
using System.Text;

namespace Rpa.Vb6;

/// <summary>
/// Minimal, bounds-checked reader for 32-bit PE files (VB5/VB6 only produce PE32).
/// Addresses are virtual addresses (VAs), as stored in VB6's structures.
/// </summary>
public sealed class PeImage
{
    private readonly byte[] _b;
    private readonly (uint Va, uint VSize, uint Raw, uint RawSize)[] _sections;

    public uint ImageBase { get; }
    public uint EntryPointVa { get; }
    public IReadOnlyList<string> ImportedDlls { get; }

    public PeImage(byte[] bytes)
    {
        _b = bytes;
        if (_b.Length < 0x40 || _b[0] != 'M' || _b[1] != 'Z') throw new InvalidDataException("Not a Windows executable (no MZ header).");
        var pe = (int)U32At(0x3C);
        if (pe <= 0 || pe + 0x78 > _b.Length || U32At(pe) != 0x00004550) throw new InvalidDataException("Not a PE file.");
        var magic = U16At(pe + 0x18);
        if (magic != 0x10B) throw new InvalidDataException("Not a 32-bit PE file. VB5/VB6 only build 32-bit executables.");
        var sectionCount = U16At(pe + 6);
        var optSize = U16At(pe + 0x14);
        EntryPointVa = U32At(pe + 0x28);
        ImageBase = U32At(pe + 0x34);
        EntryPointVa += ImageBase;

        var list = new List<(uint, uint, uint, uint)>();
        var s = pe + 0x18 + optSize;
        for (var i = 0; i < sectionCount && s + 40 <= _b.Length; i++, s += 40)
            list.Add((U32At(s + 12) + ImageBase, U32At(s + 8), U32At(s + 20), U32At(s + 16)));
        _sections = [.. list];

        ImportedDlls = ReadImports(pe);
    }

    /// <summary>File offset of a VA, or -1 when it is outside every section's file data.</summary>
    public int Offset(uint va)
    {
        foreach (var (sva, vsize, raw, rawSize) in _sections)
        {
            if (va < sva) continue;
            var delta = va - sva;
            if (delta < Math.Max(vsize, rawSize) && delta < rawSize && raw + delta < _b.Length) return (int)(raw + delta);
        }
        return -1;
    }

    /// <summary>VA of a file offset, or 0.</summary>
    public uint VaOf(int offset)
    {
        foreach (var (sva, _, raw, rawSize) in _sections)
            if (offset >= raw && offset < raw + rawSize) return sva + (uint)(offset - raw);
        return 0;
    }

    public bool IsMapped(uint va, int length) => Offset(va) is var o and >= 0 && o + length <= _b.Length;

    public uint U32(uint va, int add = 0) => U32At(Need(va, add, 4));
    public ushort U16(uint va, int add = 0) => U16At(Need(va, add, 2));
    public byte U8(uint va, int add = 0) => _b[Need(va, add, 1)];

    public Guid Guid(uint va) => new(_b.AsSpan(Need(va, 0, 16), 16));

    /// <summary>NUL-terminated string at a VA (null when va is 0 or unmapped).</summary>
    public string? CString(uint va, Encoding enc, int max = 1024)
    {
        if (va == 0) return null;
        var o = Offset(va);
        if (o < 0) return null;
        var end = o;
        while (end < _b.Length && end - o < max && _b[end] != 0) end++;
        return enc.GetString(_b, o, end - o);
    }

    /// <summary>Raw bytes [va, va + length), clipped to the file.</summary>
    public ReadOnlySpan<byte> Bytes(uint va, int length)
    {
        var o = Offset(va);
        if (o < 0) throw new InvalidDataException($"Address 0x{va:X8} is outside the file.");
        return _b.AsSpan(o, Math.Min(length, _b.Length - o));
    }

    public ReadOnlySpan<byte> File => _b;

    private int Need(uint va, int add, int size)
    {
        var o = Offset((uint)(va + add));
        if (o < 0 || o + size > _b.Length) throw new InvalidDataException($"Address 0x{va + (uint)add:X8} is outside the file.");
        return o;
    }

    private uint U32At(int o) => BinaryPrimitives.ReadUInt32LittleEndian(_b.AsSpan(o, 4));
    private ushort U16At(int o) => BinaryPrimitives.ReadUInt16LittleEndian(_b.AsSpan(o, 2));

    private List<string> ReadImports(int pe)
    {
        var dlls = new List<string>();
        try
        {
            var importRva = U32At(pe + 0x18 + 0x68);   // data directory 1 (PE32)
            if (importRva == 0) return dlls;
            for (var d = importRva + ImageBase; dlls.Count < 256; d += 20)
            {
                var nameRva = U32(d, 12);
                if (nameRva == 0) break;
                if (CString(nameRva + ImageBase, Encoding.ASCII, 260) is { Length: > 0 } n) dlls.Add(n);
            }
        }
        catch (InvalidDataException) { }   // a broken import table is not fatal for our purposes
        return dlls;
    }
}
