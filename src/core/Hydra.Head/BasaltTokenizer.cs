using System.Text.Json;

namespace Hydra.Head;

/// <summary>
/// Reads the <c>.basalt</c> model archive format (see
/// <c>tools/model_file.py</c>) with zero Python dependency. Exposes the section
/// table (TOC) and the embedded tokenizer sections, and decodes basalt token
/// ids to UTF-8 text.
/// </summary>
public class BasaltModelFileReader : IDisposable
{
    private static readonly byte[] MagicBytes = System.Text.Encoding.ASCII.GetBytes("BASALTMF");

    private readonly string _path;
    private readonly byte[] _header;
    private readonly List<(string Name, int Part, long Offset, long Size, byte[] Sha256)> _entries = new();
    private readonly List<string> _parts = new();
    private readonly List<long> _partBytes = new();

    public BasaltModelFileReader(string path)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        _header = new byte[64 * 1024];
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            fs.ReadExactly(_header, 0, _header.Length);
        }
        ParseHeader(path, _header);
    }

    private void ParseHeader(string path, byte[] header)
    {
        // HEADER = struct("<8sIIQBB6s32s")  -> 64 bytes
        if (!header.AsSpan(0, 8).SequenceEqual(MagicBytes))
            throw new InvalidDataException("not a .basalt model file");
        uint version = BitConverter.ToUInt32(header, 8);
        if (version != 2 && version != 3)
            throw new InvalidDataException($".basalt version {version} not supported (expected 2 or 3)");
        uint nSections = BitConverter.ToUInt32(header, 12);
        ulong fileBytes = BitConverter.ToUInt64(header, 16);
        byte part = header[24];
        byte extraParts = header[25];
        if (part != 0) throw new InvalidDataException("not part 1");
        // pack_id at offset 32, length 32

        _parts.Add(path);
        _partBytes.Add((long)fileBytes);

        // ENTRY = struct("<64sQQ32sB15s") -> 128 bytes, starts at 64
        const int entrySize = 128;
        const int headerSize = 64 * 1024;
        int off = 64;
        for (uint i = 0; i < nSections; i++)
        {
            if (off + entrySize > headerSize) throw new InvalidDataException("section table overflow");
            var nameBytes = header.AsSpan(off, 64);
            int nameLen = 0;
            while (nameLen < 64 && nameBytes[nameLen] != 0) nameLen++;
            var name = System.Text.Encoding.UTF8.GetString(nameBytes[..nameLen]);
            ulong sectionOffset = BitConverter.ToUInt64(header, off + 64);
            ulong sectionSize = BitConverter.ToUInt64(header, off + 72);
            var sha = new byte[32];
            Buffer.BlockCopy(header, off + 80, sha, 0, 32);
            byte sectionPart = header[off + 112];
            _entries.Add((name, sectionPart, (long)sectionOffset, (long)sectionSize, sha));
            off += entrySize;
        }

        // parts 2.. (part 1 only): PART = struct("<Q32s") -> 40 bytes
        int partTableOff = 64 + (int)nSections * entrySize;
        for (int i = 0; i < extraParts; i++)
        {
            if (partTableOff + 40 > headerSize) break;
            ulong size = BitConverter.ToUInt64(header, partTableOff);
            // pack_id check skipped for simplicity
            var partPath = PartPath(path, i + 1);
            if (!File.Exists(partPath)) throw new FileNotFoundException(partPath);
            _parts.Add(partPath);
            _partBytes.Add((long)size);
            partTableOff += 40;
        }
    }

    private static string PartPath(string first, int index)
    {
        // NAME-01.basalt -> NAME-02.basalt
        if (first.EndsWith("-01.basalt", StringComparison.Ordinal))
            return first.Substring(0, first.Length - "01.basalt".Length) + (index + 1).ToString("D2") + ".basalt";
        throw new NotSupportedException("part naming");
    }

    public int Version => _header is null ? 0 : (int)BitConverter.ToUInt32(_header, 8);

    public IReadOnlyList<string> Parts => _parts;

    // Property form
    public IReadOnlyList<string> Names => _entries.Select(e => e.Name).ToArray();

    // Method form (lowercase alias)
    public IReadOnlyList<string> names() => Names;

    // uppercase alias method
    public IReadOnlyList<string> GetNames() => Names;

    public (long Offset, long Size) Section(string name)
    {
        var e = _entries.FirstOrDefault(x => x.Name == name);
        if (e.Name is null && !_entries.Any(x => x.Name == name))
            throw new KeyNotFoundException(name);
        var found = _entries.First(x => x.Name == name);
        return (found.Offset, found.Size);
    }

    public (long Offset, long Size) section(string name) => Section(name);

    public (string File, long Offset, long Size) At(string name)
    {
        var found = _entries.First(x => x.Name == name);
        var file = (found.Part >= 0 && found.Part < _parts.Count) ? _parts[found.Part] : _parts[0];
        return (file, found.Offset, found.Size);
    }

    public (string File, long Offset, long Size) at(string name) => At(name);

    public byte[] Read(string name)
    {
        var (file, off, size) = At(name);
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        fs.Seek(off, SeekOrigin.Begin);
        var buf = new byte[size];
        int read = 0;
        while (read < buf.Length)
        {
            int r = fs.Read(buf, read, buf.Length - read);
            if (r <= 0) throw new IOException("short read");
            read += r;
        }
        return buf;
    }

    public byte[] read(string name) => Read(name);

    public bool Verify(string name)
    {
        var e = _entries.First(x => x.Name == name);
        var (file, off, size) = At(name);
        using var sha = System.Security.Cryptography.SHA256.Create();
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        fs.Seek(off, SeekOrigin.Begin);
        var buf = new byte[1 << 20];
        long left = size;
        while (left > 0)
        {
            int toRead = (int)Math.Min(buf.Length, left);
            int r = fs.Read(buf, 0, toRead);
            if (r <= 0) return false;
            sha.TransformBlock(buf, 0, r, null, 0);
            left -= r;
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return sha.Hash!.SequenceEqual(e.Sha256);
    }

    // GPT-2 byte-level BPE: bytes_to_unicode() maps each byte 0..255 to a
    // unicode codepoint. vocab.json keys are strings built from those codepoints,
    // so decoding must invert the map before UTF-8 encoding (otherwise we emit
    // mojibake like "ĠinputĊ").
    private static readonly Dictionary<char, byte> UnicodeToByte = BuildUnicodeToByte();

    private static Dictionary<char, byte> BuildUnicodeToByte()
    {
        var bs = new List<int>();
        for (int b = '!'; b <= '~'; b++) bs.Add(b);
        for (int b = 0xA1; b <= 0xAC; b++) bs.Add(b);
        for (int b = 0xAE; b <= 0xFF; b++) bs.Add(b);
        var cs = new List<int>(bs);
        int n = 0;
        for (int b = 0; b < 256; b++)
        {
            if (!bs.Contains(b))
            {
                bs.Add(b);
                cs.Add(256 + n);
                n++;
            }
        }
        var map = new Dictionary<char, byte>();
        for (int i = 0; i < bs.Count; i++)
            map[(char)cs[i]] = (byte)bs[i];
        return map;
    }

    // Tokenizer helpers
    private Dictionary<int, string>? _idToToken;
    private Dictionary<int, string> IdToToken
    {
        get
        {
            if (_idToToken is not null) return _idToToken;
            var vocabBytes = Read("tokenizer/vocab.json");
            using var doc = JsonDocument.Parse(vocabBytes);
            var map = new Dictionary<int, string>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number)
                    map[prop.Value.GetInt32()] = prop.Name;
            }
            _idToToken = map;
            return map;
        }
    }

    public string DecodeToken(int id) => IdToToken.TryGetValue(id, out var s) ? s : string.Empty;

    public byte[] DecodeTokenBytes(int id)
    {
        if (!IdToToken.TryGetValue(id, out var s) || string.IsNullOrEmpty(s))
            return Array.Empty<byte>();
        var bytes = new List<byte>(s.Length);
        foreach (var ch in s)
        {
            if (UnicodeToByte.TryGetValue(ch, out var b))
                bytes.Add(b);
            else
                // Fall back to UTF-8 for characters not in the byte map (rare).
                bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(new[] { ch }));
        }
        return bytes.ToArray();
    }

    public void Dispose() { }
}

/// <summary>Alias for the reader, exposing a tokenizer-oriented surface.</summary>
public sealed class BasaltTokenizer : BasaltModelFileReader
{
    public BasaltTokenizer(string path) : base(path) { }
    public string Decode(int id) => DecodeToken(id);
    public byte[] DecodeBytes(int id) => DecodeTokenBytes(id);
}
