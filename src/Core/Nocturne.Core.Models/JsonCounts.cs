namespace Nocturne.Core.Models;

/// <summary>
/// Counts what JSON text holds as it is read, in pieces of any length and before anything is made of it.
/// Bytes that are not JSON are counted as if they were, which gives far less than their number.
/// </summary>
/// <param name="readsText">
/// Whether a quote byte is a quote, so that the text of strings is left out of the count. It is not so in
/// UTF-16, where the byte can be half of another character. There a string can hold a bracket that opens
/// nothing, so each comma and each <c>[</c> counts as an item and a record, wherever it stands. A byte no
/// UTF-8 text holds, as the mark at the start of UTF-16 has, ends it.
/// </param>
public struct JsonCounts(bool readsText)
{
    private bool _readsText = readsText;
    private bool _inText;
    private bool _escaped;
    private int _depth;

    /// <summary>One bit for each open container, set for a list. No reader here goes past 64 deep.</summary>
    private ulong _open;

    public int Objects { get; private set; }

    /// <summary>List items, numbers and texts included. A list counts as one item more than its commas.</summary>
    public int Items { get; private set; }

    /// <summary>The <see cref="Items"/> of the outermost list and of a list directly inside the outermost container.</summary>
    public int Records { get; private set; }

    public void Add(ReadOnlySpan<byte> read)
    {
        foreach (var value in read)
        {
            if (value >= 0xFE)
            {
                _readsText = false;
                _inText = false;
                continue;
            }

            if (_inText)
            {
                if (_escaped)
                    _escaped = false;
                else if (value == '\\')
                    _escaped = true;
                else if (value == '"')
                    _inText = false;
                continue;
            }

            switch (value)
            {
                case (byte)'"':
                    _inText = _readsText;
                    break;
                case (byte)'{':
                    Objects++;
                    _depth++;
                    _open <<= 1;
                    break;
                case (byte)'[':
                    _depth++;
                    _open = (_open << 1) | 1;
                    AddItem();
                    break;
                case (byte)'}' or (byte)']':
                    _depth--;
                    _open >>= 1;
                    break;
                case (byte)',' when !_readsText || (_open & 1) == 1:
                    AddItem();
                    break;
            }
        }
    }

    private void AddItem()
    {
        Items++;
        if (!_readsText || _depth <= 2)
            Records++;
    }
}
