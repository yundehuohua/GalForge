namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room decompressor for the public aPLib bitstream format (used by Enigma Virtual Box compressed chunks).
/// Implemented from the published format description; no third-party source code is copied.
/// </summary>
internal static class APLibDecompressor
{
    public static byte[] Decompress(byte[] source, int expectedOutputSize)
    {
        if (expectedOutputSize < 0)
            throw new FormatFailure(DiagnosticCode.MalformedData, "aPLib output size is negative.");
        if (expectedOutputSize == 0)
            return [];
        if (source.Length == 0)
            throw new FormatFailure(DiagnosticCode.MalformedData, "aPLib stream is empty.");

        byte[] output = new byte[expectedOutputSize];
        int inputPos = 0;
        int outputPos = 0;
        int tag = 0;
        int bitCount = 0;

        int NextByte()
        {
            if (inputPos >= source.Length)
                throw new FormatFailure(DiagnosticCode.MalformedData, "Truncated aPLib stream.");
            return source[inputPos++];
        }

        int GetBit()
        {
            bitCount--;
            if (bitCount < 0)
            {
                tag = NextByte();
                bitCount = 7;
            }
            int bit = (tag >> 7) & 1;
            tag = (tag << 1) & 0xFF;
            return bit;
        }

        int GetGamma()
        {
            long result = 1;
            while (true)
            {
                result = (result << 1) + GetBit();
                if (result > int.MaxValue)
                    throw new FormatFailure(DiagnosticCode.MalformedData, "aPLib gamma value overflows.");
                if (GetBit() == 0)
                    return (int)result;
            }
        }

        void AppendByte(int value)
        {
            if (outputPos >= output.Length)
                throw new FormatFailure(DiagnosticCode.MalformedData, "aPLib stream expands beyond the expected size.");
            output[outputPos++] = (byte)value;
        }

        void CopyMatch(int offset, int length)
        {
            if (offset <= 0 || offset > outputPos || length < 0 || length > output.Length - outputPos)
                throw new FormatFailure(DiagnosticCode.MalformedData, "aPLib back-reference is out of range.");
            for (int i = 0; i < length; i++)
            {
                output[outputPos] = output[outputPos - offset];
                outputPos++;
            }
        }

        AppendByte(NextByte());
        int lastOffset = -1;
        int lwm = 0;
        bool done = false;
        while (!done)
        {
            if (GetBit() != 0)
            {
                if (GetBit() != 0)
                {
                    if (GetBit() != 0)
                    {
                        int offset = 0;
                        for (int i = 0; i < 4; i++)
                            offset = (offset << 1) + GetBit();
                        if (offset != 0)
                            CopyMatch(offset, 1);
                        else
                            AppendByte(0);
                        lwm = 0;
                    }
                    else
                    {
                        int offset = NextByte();
                        int length = 2 + (offset & 1);
                        offset >>= 1;
                        if (offset != 0)
                            CopyMatch(offset, length);
                        else
                            done = true;
                        lastOffset = offset;
                        lwm = 1;
                    }
                }
                else
                {
                    int gamma = GetGamma();
                    if (lwm == 0 && gamma == 2)
                    {
                        CopyMatch(lastOffset, GetGamma());
                    }
                    else
                    {
                        long offset = ((long)(lwm == 0 ? gamma - 3 : gamma - 2) << 8) + NextByte();
                        if (offset <= 0 || offset > int.MaxValue)
                            throw new FormatFailure(DiagnosticCode.MalformedData, "aPLib back-reference is out of range.");
                        int length = GetGamma();
                        if (offset >= 32000) length++;
                        if (offset >= 1280) length++;
                        if (offset < 128) length += 2;
                        CopyMatch((int)offset, length);
                        lastOffset = (int)offset;
                    }
                    lwm = 1;
                }
            }
            else
            {
                AppendByte(NextByte());
                lwm = 0;
            }
        }

        if (outputPos != expectedOutputSize)
        {
            throw new FormatFailure(
                DiagnosticCode.MalformedData,
                $"aPLib output size mismatch: decoded {outputPos} bytes, expected {expectedOutputSize}.");
        }

        return output;
    }
}
