namespace KingbaseConnector.Protocol;

internal sealed class PgPrefixedHexDecoder
{
    int _prefix;
    int _high = -1;
    bool _complete;
    bool _failed;

    internal int Convert(byte[] input, int offset, int count, byte[] output, int outputOffset, int outputCount, out int consumed)
    {
        if (input is null) throw new ArgumentNullException(nameof(input));
        if (output is null) throw new ArgumentNullException(nameof(output));
        if (offset < 0 || count < 0 || offset > input.Length - count) throw new ArgumentOutOfRangeException(nameof(count));
        if (outputOffset < 0 || outputCount < 0 || outputOffset > output.Length - outputCount) throw new ArgumentOutOfRangeException(nameof(outputCount));
        if (_complete || _failed) throw new InvalidOperationException("The prefixed-hex decoder is no longer active.");
        consumed = 0;
        var written = 0;
        while (consumed < count && written < outputCount)
        {
            var value = input[offset + consumed];
            if (_prefix < 2)
            {
                var valid = _prefix == 0 ? value == (byte)'0' : value == (byte)'x' || value == (byte)'X';
                if (!valid) throw Invalid();
                _prefix++;
                consumed++;
                continue;
            }
            var digit = Hex(value);
            if (digit < 0) throw Invalid();
            consumed++;
            if (_high < 0) _high = digit;
            else
            {
                output[outputOffset + written++] = (byte)((_high << 4) | digit);
                _high = -1;
            }
        }
        return written;
    }

    internal void Complete()
    {
        if (_complete) return;
        if (_failed || _prefix != 2 || _high >= 0) throw Invalid();
        _complete = true;
    }

    FormatException Invalid()
    {
        _failed = true;
        return new FormatException("Invalid streamed native binary hex text.");
    }

    static int Hex(byte value) => value switch
    {
        >= (byte)'0' and <= (byte)'9' => value - (byte)'0',
        >= (byte)'a' and <= (byte)'f' => value - (byte)'a' + 10,
        >= (byte)'A' and <= (byte)'F' => value - (byte)'A' + 10,
        _ => -1
    };
}
