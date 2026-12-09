using System;
using System.Collections.Generic;

namespace Helion.ACS;

/// <summary>
/// Strictly parses an ACSVM v1.0 serialized environment state and strips leaked
/// per-thread native PrintBuf payloads (replacing each non-empty PrintBuf with an
/// empty 0-byte, 0-frame PrintBuf) so legacy saves bloated by HelionACS's missing
/// printBuf.drop() load cleanly without 50-100 MB per-thread buffers or periodic
/// realloc frame spikes.
/// If any structural validation check fails, returns false so callers fall back
/// to the unmodified ACS state buffer.
/// </summary>
public static class AcsStateCompactor
{
    private const int MaxLocalRegisters = 65536;
    private const int MaxThreadInfoWords = 16;

    public static bool TryStripLeakedPrintBuffers(ReadOnlySpan<byte> data, out byte[] compacted, out long strippedBytes)
    {
        compacted = [];
        strippedBytes = 0;

        if (data.Length < 16)
            return false;

        // Header: "ACSVM\0" + version (0x01, 0x00)
        if (data[0] != (byte)'A' || data[1] != (byte)'C' || data[2] != (byte)'S' ||
            data[3] != (byte)'V' || data[4] != (byte)'M' || data[5] != 0 ||
            data[6] != 1 || data[7] != 0)
            return false;

        int off = 8;

        // 1. StringTable
        if (!TryReadVln(data, ref off, out ulong strCount) || strCount > (ulong)data.Length)
            return false;
        for (ulong i = 0; i < strCount; i++)
        {
            if (off >= data.Length)
                return false;
            byte present = data[off++];
            if (present > 1)
                return false;
            if (present == 1)
            {
                if (!TryReadVln(data, ref off, out ulong slen) || slen > (ulong)(data.Length - off))
                    return false;
                off += (int)slen;
                if (!TryReadVln(data, ref off, out _)) // lockCount
                    return false;
            }
        }

        // 2. FunctionTable
        if (!TryReadVln(data, ref off, out ulong funcCount) || funcCount > (ulong)data.Length)
            return false;
        for (ulong i = 0; i < funcCount; i++)
        {
            if (!TryReadVln(data, ref off, out _) ||
                !TryReadVln(data, ref off, out _) ||
                !TryReadVln(data, ref off, out _) ||
                !TryReadVln(data, ref off, out _))
                return false;
        }
        if (!TryReadVln(data, ref off, out _)) // nextFuncId
            return false;

        // 3. GlobalScope -> HubScopes -> MapScopes -> Threads
        // Both GlobalScope and HubScope store: active, id, dense arrA (VLN count + count Arrays),
        // dense vars (VLN count + count VLNs), reserved (VLN 0).
        var replacements = new List<(int Start, int End)>();
        long totalPayloadBytes = 0;

        if (!TryReadVln(data, ref off, out ulong gsActive) || gsActive > 1 ||
            !TryReadVln(data, ref off, out _)) // gsId
            return false;

        if (!TryReadVln(data, ref off, out ulong gArrCount) || gArrCount > 65536)
            return false;
        for (ulong a = 0; a < gArrCount; a++)
        {
            if (!TrySkipArray(data, ref off))
                return false;
        }

        if (!TryReadVln(data, ref off, out ulong gVarCount) || gVarCount > (ulong)data.Length)
            return false;
        for (ulong v = 0; v < gVarCount; v++)
        {
            if (!TryReadVln(data, ref off, out _))
                return false;
        }

        if (!TryReadVln(data, ref off, out _))
            return false;

        if (!TryReadVln(data, ref off, out ulong hubScopeCount) || hubScopeCount > 65536)
            return false;
        for (ulong hs = 0; hs < hubScopeCount; hs++)
        {
            if (!TryReadVln(data, ref off, out ulong hsActive) || hsActive > 1 ||
                !TryReadVln(data, ref off, out _)) // hsId
                return false;

            if (!TryReadVln(data, ref off, out ulong hArrCount) || hArrCount > 65536)
                return false;
            for (ulong a = 0; a < hArrCount; a++)
            {
                if (!TrySkipArray(data, ref off))
                    return false;
            }

            if (!TryReadVln(data, ref off, out ulong hVarCount) || hVarCount > (ulong)data.Length)
                return false;
            for (ulong v = 0; v < hVarCount; v++)
            {
                if (!TryReadVln(data, ref off, out _))
                    return false;
            }

            if (!TryReadVln(data, ref off, out _))
                return false;

            if (!TryReadVln(data, ref off, out ulong mapScopeCount) || mapScopeCount > 65536)
                return false;
            for (ulong ms = 0; ms < mapScopeCount; ms++)
            {
                if (!TryReadVln(data, ref off, out _) ||
                    !TryReadVln(data, ref off, out _) ||
                    !TryReadVln(data, ref off, out _) ||
                    !TryReadVln(data, ref off, out _))
                    return false;

                if (!TryReadVln(data, ref off, out ulong modCount) || modCount > 65536)
                    return false;
                for (ulong m = 0; m < modCount; m++)
                {
                    if (!TryReadVln(data, ref off, out _) || !TryReadVln(data, ref off, out _))
                        return false;
                }
                for (ulong m = 0; m < modCount; m++)
                {
                    if (!TryReadVln(data, ref off, out ulong mArrCount) || mArrCount > 65536)
                        return false;
                    for (ulong a = 0; a < mArrCount; a++)
                    {
                        if (!TrySkipArray(data, ref off))
                            return false;
                    }
                    if (!TryReadVln(data, ref off, out ulong mVarCount) || mVarCount > (ulong)data.Length)
                        return false;
                    for (ulong v = 0; v < mVarCount; v++)
                    {
                        if (!TryReadVln(data, ref off, out _))
                            return false;
                    }
                }

                if (!TryParseThreads(data, ref off, replacements, ref totalPayloadBytes))
                    return false;
            }
        }

        // Exact EOF validation: must end with the single trailing 0x00 terminator (or exact EOF)
        if (off + 1 == data.Length && data[off] == 0)
            off++;
        if (off != data.Length)
            return false;

        if (replacements.Count == 0 || totalPayloadBytes == 0)
            return false;

        // Compute exact output length: each replaced [pbStart..pbEnd) becomes 2 bytes (0x00, 0x00)
        long newLength = data.Length;
        for (int i = 0; i < replacements.Count; i++)
            newLength -= (replacements[i].End - replacements[i].Start) - 2;

        if (newLength <= 0 || newLength >= data.Length)
            return false;

        compacted = new byte[newLength];
        int srcPos = 0;
        int dstPos = 0;
        for (int i = 0; i < replacements.Count; i++)
        {
            var (start, end) = replacements[i];
            int chunkLen = start - srcPos;
            if (chunkLen > 0)
            {
                data.Slice(srcPos, chunkLen).CopyTo(compacted.AsSpan(dstPos, chunkLen));
                dstPos += chunkLen;
            }
            compacted[dstPos++] = 0;
            compacted[dstPos++] = 0;
            srcPos = end;
        }

        int tailLen = data.Length - srcPos;
        if (tailLen > 0)
        {
            data.Slice(srcPos, tailLen).CopyTo(compacted.AsSpan(dstPos, tailLen));
            dstPos += tailLen;
        }

        if (dstPos != compacted.Length)
        {
            compacted = [];
            return false;
        }

        strippedBytes = totalPayloadBytes;
        return true;
    }

    private static bool TryParseThreads(
        ReadOnlySpan<byte> data,
        ref int off,
        List<(int Start, int End)> replacements,
        ref long totalPayloadBytes)
    {
        if (!TryReadVln(data, ref off, out ulong threadCount) || threadCount > 65536)
            return false;

        for (ulong t = 0; t < threadCount; t++)
        {
            // ModuleName (strIdx, num) + codePtr
            if (!TryReadVln(data, ref off, out _) ||
                !TryReadVln(data, ref off, out _) ||
                !TryReadVln(data, ref off, out _))
                return false;

            // callStk: only proceed strictly when empty so we never misparse CallFrame entries
            if (!TryReadVln(data, ref off, out ulong callSize) || callSize != 0)
                return false;

            // dataStk
            if (!TryReadVln(data, ref off, out ulong dataSize) || dataSize > (ulong)data.Length)
                return false;
            for (ulong i = 0; i < dataSize; i++)
            {
                if (!TryReadVln(data, ref off, out _))
                    return false;
            }

            // ThreadState: only accept verified 1-word states (Running=1, WaitTics=2)
            if (!TryReadVln(data, ref off, out ulong state) || (state != 1 && state != 2))
                return false;
            if (!TryReadVln(data, ref off, out _))
                return false;

            // Script reference + scope header
            if (!TryReadVln(data, ref off, out _) ||
                !TryReadVln(data, ref off, out _) ||
                !TryReadVln(data, ref off, out _) ||
                !TryReadVln(data, ref off, out _) ||
                !TryReadVln(data, ref off, out _))
                return false;

            if (!TryReadVln(data, ref off, out ulong extraCount) || extraCount > 65536)
                return false;
            for (ulong i = 0; i < extraCount; i++)
            {
                if (!TryReadVln(data, ref off, out _))
                    return false;
            }

            // localArr
            if (!TrySkipArray(data, ref off))
                return false;

            // localReg (cap, count, count VLNs)
            if (!TryReadVln(data, ref off, out ulong lrCap) ||
                !TryReadVln(data, ref off, out ulong lrCount) ||
                lrCap != lrCount || lrCap > MaxLocalRegisters)
                return false;
            for (ulong i = 0; i < lrCount; i++)
            {
                if (!TryReadVln(data, ref off, out _))
                    return false;
            }

            // PrintBuf: VLN(dataSize), VLN(topFrameSize), raw[dataSize]
            int pbStart = off;
            if (!TryReadVln(data, ref off, out ulong pbSize) ||
                !TryReadVln(data, ref off, out ulong pbTop) ||
                pbSize > (ulong)(data.Length - off))
                return false;
            off += (int)pbSize;
            int pbEnd = off;

            if (pbSize > 0 || pbTop > 0)
            {
                replacements.Add((pbStart, pbEnd));
                totalPayloadBytes += (long)pbSize;
            }

            // ThreadInfo
            if (off >= data.Length)
                return false;
            byte hasInfo = data[off++];
            if (hasInfo > 1)
                return false;
            if (hasInfo == 1)
            {
                if (!TryReadVln(data, ref off, out _) ||
                    !TryReadVln(data, ref off, out _) ||
                    !TryReadVln(data, ref off, out ulong wordCount) ||
                    wordCount > MaxThreadInfoWords)
                    return false;
                for (ulong i = 0; i < wordCount; i++)
                {
                    if (!TryReadVln(data, ref off, out _))
                        return false;
                }
            }

            // Trailing thread active flag
            if (off >= data.Length)
                return false;
            byte trail = data[off++];
            if (trail > 1)
                return false;
        }

        return true;
    }

    private static bool TrySkipArray(ReadOnlySpan<byte> data, ref int off)
    {
        while (true)
        {
            if (!TryReadVln(data, ref off, out _) || !TryReadVln(data, ref off, out ulong count))
                return false;
            if (count == 0)
                return true;
            if (count > (ulong)data.Length)
                return false;
            for (ulong i = 0; i < count; i++)
            {
                if (!TryReadVln(data, ref off, out _))
                    return false;
            }
        }
    }

    private static bool TryReadVln(ReadOnlySpan<byte> data, ref int off, out ulong value)
    {
        value = 0;
        for (int i = 0; i < 10; i++)
        {
            if (off >= data.Length)
                return false;
            byte b = data[off++];
            if (i == 9 && (b & 0x7E) != 0)
                return false;
            value = (value << 7) | (uint)(b & 0x7F);
            if ((b & 0x80) == 0)
                return true;
        }
        return false;
    }
}
