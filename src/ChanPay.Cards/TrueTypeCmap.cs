using System.Buffers.Binary;

namespace ChanPay.Cards;

internal sealed class TrueTypeCmap
{
    private readonly (int Format, uint Offset)[] _subtables;
    private readonly byte[] _data;

    public TrueTypeCmap(byte[] font)
    {
        _data = font;
        var tableCount = ReadUInt16(font, 4);
        var cmapOffset = -1;
        var cmapLength = -1;
        for (var index = 0; index < tableCount; index++)
        {
            var entry = 12 + index * 16;
            if (font[entry] == 'c' && font[entry + 1] == 'm' && font[entry + 2] == 'a' && font[entry + 3] == 'p')
            {
                cmapOffset = ReadUInt32(font, entry + 8);
                cmapLength = ReadUInt32(font, entry + 12);
                break;
            }
        }

        if (cmapOffset < 0 || cmapOffset + 4 > font.Length)
            throw new InvalidOperationException("埋め込みフォントにcmapテーブルがありません。");

        var subtableCount = ReadUInt16(font, cmapOffset + 2);
        var records = new List<(int Format, uint Offset)>();
        for (var index = 0; index < subtableCount; index++)
        {
            var record = cmapOffset + 4 + index * 8;
            if (record + 8 > font.Length)
                throw new InvalidOperationException("埋め込みフォントのcmapテーブルが不正です。");
            var offset = cmapOffset + (int)ReadUInt32(font, record + 4);
            var format = ReadUInt16(font, offset);
            if (format is 4 or 12)
                records.Add((format, (uint)offset));
        }

        _subtables = records.OrderByDescending(item => item.Format).ToArray();
        if (_subtables.Length == 0)
            throw new InvalidOperationException("埋め込みフォントにUnicode cmapがありません。");
        _ = cmapLength;
    }

    public bool ContainsGlyph(int codePoint) =>
        _subtables.Any(subtable => subtable.Format switch
        {
            12 => LookupFormat12(subtable.Offset, codePoint) != 0,
            4 => codePoint <= char.MaxValue && LookupFormat4(subtable.Offset, codePoint) != 0,
            _ => false
        });

    private ushort LookupFormat4(uint tableOffset, int codePoint)
    {
        var offset = (int)tableOffset;
        var segmentCount = ReadUInt16(_data, offset + 6) / 2;
        var endCodeOffset = offset + 14;
        var startCodeOffset = endCodeOffset + segmentCount * 2 + 2;
        var idDeltaOffset = startCodeOffset + segmentCount * 2;
        var idRangeOffsetOffset = idDeltaOffset + segmentCount * 2;

        for (var index = 0; index < segmentCount; index++)
        {
            var end = ReadUInt16(_data, endCodeOffset + index * 2);
            var start = ReadUInt16(_data, startCodeOffset + index * 2);
            if (codePoint > end)
                continue;
            if (codePoint < start)
                return 0;

            var delta = ReadUInt16(_data, idDeltaOffset + index * 2);
            var rangeOffsetPosition = idRangeOffsetOffset + index * 2;
            var rangeOffset = ReadUInt16(_data, rangeOffsetPosition);
            if (rangeOffset == 0)
                return (ushort)((codePoint + delta) & 0xffff);

            var glyphPosition = rangeOffsetPosition + rangeOffset + (codePoint - start) * 2;
            if (glyphPosition + 1 >= _data.Length)
                return 0;
            var glyph = ReadUInt16(_data, glyphPosition);
            return glyph == 0 ? (ushort)0 : (ushort)((glyph + delta) & 0xffff);
        }

        return 0;
    }

    private uint LookupFormat12(uint tableOffset, int codePoint)
    {
        var offset = (int)tableOffset;
        var groupCount = (int)ReadUInt32(_data, offset + 12);
        var low = 0;
        var high = groupCount - 1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            var group = offset + 16 + middle * 12;
            var start = (int)ReadUInt32(_data, group);
            var end = (int)ReadUInt32(_data, group + 4);
            var glyphStart = (uint)ReadUInt32(_data, group + 8);
            if (codePoint < start)
                high = middle - 1;
            else if (codePoint > end)
                low = middle + 1;
            else
                return glyphStart + (uint)(codePoint - start);
        }

        return 0;
    }

    private static ushort ReadUInt16(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2));

    private static int ReadUInt32(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4)) is var value ? (int)value : throw new InvalidOperationException();
}
