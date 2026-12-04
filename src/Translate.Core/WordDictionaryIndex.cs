using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Translate.Core;

/// <summary>Keep the compact UTF-8 data and row offsets. Only a matched entry's senses become managed strings.</summary>
internal sealed class WordDictionaryIndex
{
    private readonly byte[] _data;
    private readonly Row[] _rows;
    private readonly int _longestKey;
    private readonly record struct Row(int Start, int Length, int KeyLength);

    internal WordDictionaryIndex(byte[] data)
    {
        _data = data;
        var rows = new List<Row>();
        int pos = data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        bool sorted = true;
        while (pos < data.Length)
        {
            int eol = data.AsSpan(pos).IndexOf((byte)'\n');
            int len = eol < 0 ? data.Length - pos : eol;
            if (len > 0 && data[pos + len - 1] == '\r') len--;
            int tab = data.AsSpan(pos, len).IndexOf((byte)'\t');
            if (tab > 0 && tab < len - 1)
            {
                var row = new Row(pos, len, tab);
                if (sorted && rows.Count > 0 && Compare(rows[^1], row) > 0) sorted = false;
                rows.Add(row);
                _longestKey = Math.Max(_longestKey, tab);
            }
            pos = eol < 0 ? data.Length : pos + eol + 1;
        }
        if (!sorted) rows.Sort(Compare);
        _rows = rows.ToArray();
    }

    internal static WordDictionaryIndex ReadGzip(Stream data)
    {
        // Embedded resources are seekable, single-member gzip files. The footer gives the size
        // of the decompressed dictionary; using it avoids a second copy during cold startup.
        if (!data.CanSeek || data.Length < 18) throw new InvalidDataException("Invalid embedded word data");
        data.Seek(-4, SeekOrigin.End);
        Span<byte> size = stackalloc byte[4];
        data.ReadExactly(size);
        uint expected = BinaryPrimitives.ReadUInt32LittleEndian(size);
        if (expected > Array.MaxLength) throw new InvalidDataException("Invalid embedded word data size");
        data.Position = 0;
        var bytes = new byte[(int)expected];
        using var gz = new GZipStream(data, CompressionMode.Decompress, leaveOpen: true);
        gz.ReadExactly(bytes);
        if (gz.ReadByte() != -1) throw new InvalidDataException("Unexpected extra word data");
        return new WordDictionaryIndex(bytes);
    }

    private ReadOnlySpan<byte> Key(Row row) => _data.AsSpan(row.Start, row.KeyLength);

    private int Compare(Row a, Row b)
    {
        var order = Key(a).SequenceCompareTo(Key(b));
        return order != 0 ? order : a.Start.CompareTo(b.Start);
    }

    internal WordEntry? Find(string headword, string defaultSource, bool tagged = false)
    {
        // All encoded strings use at least one byte per UTF-16 code unit.
        if (headword.Length > _longestKey) return null;
        int bytes = Encoding.UTF8.GetByteCount(headword);
        if (bytes > _longestKey) return null;
        Span<byte> key = bytes <= 256 ? stackalloc byte[bytes] : new byte[bytes];
        Encoding.UTF8.GetBytes(headword, key);
        int lo = 0, hi = _rows.Length;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (Key(_rows[mid]).SequenceCompareTo(key) < 0) lo = mid + 1;
            else hi = mid;
        }
        if (lo >= _rows.Length || !Key(_rows[lo]).SequenceEqual(key)) return null;
        var senses = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sources = new List<string>(1);
        while (lo < _rows.Length && Key(_rows[lo]).SequenceEqual(key))
        {
            var row = _rows[lo++];
            var cells = _data.AsSpan(row.Start + row.KeyLength + 1, row.Length - row.KeyLength - 1);
            var rowSource = defaultSource;
            if (tagged && cells.StartsWith("@src="u8))
            {
                int end = cells.IndexOf((byte)'\t');
                if (end < 0) continue;
                rowSource = Encoding.UTF8.GetString(cells[5..end]) switch {
                    "wordnet" => "WordNet 英汉词典",
                    "wikdict" => "WikDict / FreeDict 英汉词典",
                    "edited" => "Translate 项目校订",
                    "wordnet+edited" => "WordNet · Translate 校订",
                    "wikdict+edited" => "WikDict / FreeDict · Translate 校订",
                    _ => defaultSource
                };
                cells = cells[(end + 1)..];
            }
            bool hasMeaning = false;
            foreach (var range in ((ReadOnlySpan<byte>)cells).Split((byte)'\t'))
            {
                var sense = Encoding.UTF8.GetString(cells[range]).Trim();
                if (sense.Length == 0) continue;
                hasMeaning = true;
                if (seen.Add(sense)) senses.Add(sense);
            }
            if (hasMeaning && !sources.Contains(rowSource)) sources.Add(rowSource);
        }
        return senses.Count == 0 ? null : new WordEntry(senses.AsReadOnly(), string.Join("、", sources));
    }
}
