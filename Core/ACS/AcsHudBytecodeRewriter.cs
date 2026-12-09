using System;
using System.Collections.Generic;

namespace Helion.ACS;

/// <summary>
/// Rewrites ZDoom ACS PCD_ENDHUDMESSAGE (161) and PCD_ENDHUDMESSAGEBOLD (162) instructions
/// in ACSE/ACSe bytecode into fixed-arity unused single-byte opcodes (105..110) so ACSVM
/// pops the exact number of required/optional arguments on every HudMessage call.
/// Without exact popping, HelionACS's fixed-size native dataStk overflows after ~100-350 tics
/// of looping HUD scripts (such as Doom EXP's Rank/Slide/BuyMenu overlays).
/// </summary>
public static class AcsHudBytecodeRewriter
{
    public const byte OpHudEndNoOpt = 105; // stackArgC = 6 (no PCD_OPTHUDMESSAGE)
    public const byte OpHudEndOpt1 = 106;  // stackArgC = 1
    public const byte OpHudEndOpt2 = 107;  // stackArgC = 2
    public const byte OpHudEndOpt3 = 108;  // stackArgC = 3
    public const byte OpHudEndOpt4 = 109;  // stackArgC = 4
    public const byte OpHudEndOpt0 = 110;  // stackArgC = 0
    public const byte OpGameTypeSoloNet = 111;     // LOADACS GameType() in Solo-Net cooperative single player
    public const byte OpSinglePlayerSoloNet = 112; // LOADACS SinglePlayer() in Solo-Net cooperative single player

    // Zero-leak C# print buffer opcodes (same byte width as originals in both ACSe and ACSE).
    // Replaces non-StrParam Print/PrintBold/HudMessage/Log blocks so HelionACS's native PrintBuf
    // (which lacks printBuf.drop() on EndPrint/HudMessage/Log) never leaks unbounded memory.
    public const int OpCsBeginPrint = 113;   // replaces PCD_BEGINPRINT (85), 1-byte ACSe
    public const int OpCsPrintString = 114;  // replaces PCD_PRINTSTRING (87), 1-byte ACSe
    public const int OpCsPrintNumber = 115;  // replaces PCD_PRINTNUMBER (88), 1-byte ACSe
    public const int OpCsPrintChar = 116;    // replaces PCD_PRINTCHARACTER (89), 1-byte ACSe
    public const int OpCsPrintFixed = 117;   // replaces PCD_PRINTFIXED (157), 1-byte ACSe
    public const int OpCsPrintName = 118;    // replaces PCD_PRINTNAME (131), 1-byte ACSe
    public const int OpCsPrintLocale = 123;  // replaces PCD_PRINTLOCALIZED (158), 1-byte ACSe
    public const int OpCsEndPrint = 163;     // replaces PCD_ENDPRINT (86), 1-byte ACSe
    public const int OpCsEndPrintBold = 164; // replaces PCD_ENDPRINTBOLD (101), 1-byte ACSe
    public const int OpCsPrintHudMore = 218; // replaces PCD_MOREHUDMESSAGE (159), 1-byte ACSe
    public const int OpCsPrintBinary = 277;  // replaces PCD_PRINTBINARY (349), 2-byte ACSe
    public const int OpCsPrintHex = 278;     // replaces PCD_PRINTHEX (350), 2-byte ACSe
    public const int OpCsPrintBind = 279;    // replaces PCD_PRINTBIND (333), 2-byte ACSe
    public const int OpCsEndLog = 383;       // replaces PCD_ENDLOG (270), 2-byte ACSe

    public static byte[] Rewrite(byte[] data, out int rewrittenCount, out int unrewrittenCount, List<string>? scriptNames = null, bool disableDeathOverlayScripts = false, bool soloNetGameTypeCompat = false)
    {
        rewrittenCount = 0;
        unrewrittenCount = 0;

        if (!TryGetLayout(data, out bool little, out int codeStart, out int codeEnd, out int chunkStart, out int chunkEnd))
            return data;

        var entryPoints = new List<int>();
        var deathEntryPoints = disableDeathOverlayScripts ? new List<int>() : null;
        var funcArgCounts = new List<int>();
        byte[]? copy = null;
        ParseChunks(data, little, chunkStart, chunkEnd, entryPoints, deathEntryPoints, funcArgCounts, scriptNames, ref copy);

        if (entryPoints.Count == 0)
            entryPoints.Add(codeStart);

        var visited = new bool[codeEnd];
        var worklist = new Stack<(int Pc, bool InHud, bool SawOpt, int OptDepth)>();

        for (int i = 0; i < entryPoints.Count; i++)
        {
            int ep = entryPoints[i];
            if (ep >= codeStart && ep < codeEnd)
                worklist.Push((ep, false, false, 0));
        }

        while (worklist.Count > 0)
        {
            var (pc, inHud, sawOpt, optDepth) = worklist.Pop();

            while (pc >= codeStart && pc < codeEnd && !visited[pc])
            {
                int instrPc = pc;
                visited[instrPc] = true;

                if (!ReadOpcode(data, codeEnd, little, ref pc, out int pcd))
                    break;

                if (soloNetGameTypeCompat && (pcd == 91 || pcd == 135))
                {
                    byte replacement = pcd == 91 ? OpGameTypeSoloNet : OpSinglePlayerSoloNet;
                    copy ??= (byte[])data.Clone();
                    if (little)
                    {
                        copy[instrPc] = replacement;
                    }
                    else if (instrPc + 4 <= codeEnd)
                    {
                        copy[instrPc] = replacement;
                        copy[instrPc + 1] = 0;
                        copy[instrPc + 2] = 0;
                        copy[instrPc + 3] = 0;
                    }
                }

                if (pcd == 159) // PCD_MOREHUDMESSAGE
                {
                    inHud = true;
                    sawOpt = false;
                    optDepth = 0;
                    continue;
                }

                if (pcd == 160) // PCD_OPTHUDMESSAGE
                {
                    inHud = true;
                    sawOpt = true;
                    optDepth = 0;
                    continue;
                }

                if (pcd == 161 || pcd == 162) // PCD_ENDHUDMESSAGE / PCD_ENDHUDMESSAGEBOLD
                {
                    byte replacement = 0;
                    if (!sawOpt)
                        replacement = OpHudEndNoOpt;
                    else if (optDepth == 0)
                        replacement = OpHudEndOpt0;
                    else if (optDepth >= 1 && optDepth <= 4)
                        replacement = (byte)(OpHudEndNoOpt + optDepth);

                    if (replacement != 0)
                    {
                        copy ??= (byte[])data.Clone();
                        if (little)
                        {
                            copy[instrPc] = replacement;
                        }
                        else
                        {
                            copy[instrPc] = replacement;
                            copy[instrPc + 1] = 0;
                            copy[instrPc + 2] = 0;
                            copy[instrPc + 3] = 0;
                        }
                        rewrittenCount++;
                    }
                    else
                    {
                        unrewrittenCount++;
                    }

                    inHud = false;
                    sawOpt = false;
                    optDepth = 0;
                    continue;
                }

                if (!AdvanceOperands(data, codeEnd, little, pcd, ref pc, out int imm0, out int branchTarget, out bool isTerminator, worklist))
                    break;

                if (branchTarget >= codeStart && branchTarget < codeEnd && !visited[branchTarget])
                    worklist.Push((branchTarget, inHud, sawOpt, optDepth));

                if (inHud && sawOpt)
                    optDepth += GetStackDelta(pcd, imm0, funcArgCounts);

                if (isTerminator)
                    break;
            }
        }

        RewritePrintBlocks(data, little, codeStart, codeEnd, entryPoints, ref copy);

        if (disableDeathOverlayScripts && deathEntryPoints != null)
        {
            for (int i = 0; i < deathEntryPoints.Count; i++)
            {
                int deathEp = deathEntryPoints[i];
                if (deathEp < codeStart || deathEp >= codeEnd)
                    continue;
                if (!IsDeathOverlayScript(data, little, codeStart, codeEnd, deathEp))
                    continue;

                copy ??= (byte[])data.Clone();
                if (little)
                {
                    copy[deathEp] = 1; // PCD_TERMINATE
                }
                else if (deathEp + 4 <= codeEnd)
                {
                    copy[deathEp] = 1; // PCD_TERMINATE
                    copy[deathEp + 1] = 0;
                    copy[deathEp + 2] = 0;
                    copy[deathEp + 3] = 0;
                }
            }
        }

        return copy ?? data;
    }

    private sealed class PrintBlock(int beginPc)
    {
        public readonly int BeginPc = beginPc;
        public bool Tainted;
        public readonly List<(int Pc, int Pcd)> ContentOps = [];
        public readonly List<(int Pc, int Pcd)> Terminators = [];
    }

    private static void WriteOpcode(byte[] copy, int instrPc, int codeEnd, bool little, int replacement)
    {
        if (little)
        {
            if (replacement < 240)
            {
                copy[instrPc] = (byte)replacement;
            }
            else if (instrPc + 1 < codeEnd)
            {
                int adj = replacement - 240;
                copy[instrPc] = (byte)(240 + (adj >> 8));
                copy[instrPc + 1] = (byte)(adj & 0xFF);
            }
        }
        else if (instrPc + 4 <= codeEnd)
        {
            copy[instrPc] = (byte)(replacement & 0xFF);
            copy[instrPc + 1] = (byte)((replacement >> 8) & 0xFF);
            copy[instrPc + 2] = (byte)((replacement >> 16) & 0xFF);
            copy[instrPc + 3] = (byte)((replacement >> 24) & 0xFF);
        }
    }

    private static void RewritePrintBlocks(byte[] data, bool little, int codeStart, int codeEnd, List<int> entryPoints, ref byte[]? copy)
    {
        var blocksByBeginPc = new Dictionary<int, PrintBlock>();
        var opOwner = new Dictionary<int, PrintBlock>();
        var visitedDepth = new int[codeEnd];
        Array.Fill(visitedDepth, -1);
        var visitedTop = new PrintBlock?[codeEnd];
        var worklist = new Stack<(int Pc, PrintBlock[] Stack)>();
        var switchTargets = new List<int>();

        for (int i = 0; i < entryPoints.Count; i++)
        {
            int ep = entryPoints[i];
            if (ep >= codeStart && ep < codeEnd)
                worklist.Push((ep, Array.Empty<PrintBlock>()));
        }

        static void TaintStack(PrintBlock[] stack)
        {
            for (int i = 0; i < stack.Length; i++)
                stack[i].Tainted = true;
        }

        void PushTarget(int target, PrintBlock[] stack)
        {
            if (target < codeStart || target >= codeEnd)
                return;

            int prevDepth = visitedDepth[target];
            if (prevDepth == -1)
            {
                worklist.Push((target, stack));
            }
            else if (prevDepth != stack.Length || (stack.Length > 0 && visitedTop[target] != stack[^1]))
            {
                if (visitedTop[target] is { } prevBlock)
                    prevBlock.Tainted = true;
                TaintStack(stack);
            }
        }

        while (worklist.Count > 0)
        {
            var (pc, stack) = worklist.Pop();

            while (pc >= codeStart && pc < codeEnd)
            {
                int prevDepth = visitedDepth[pc];
                if (prevDepth != -1)
                {
                    if (prevDepth != stack.Length || (stack.Length > 0 && visitedTop[pc] != stack[^1]))
                    {
                        if (visitedTop[pc] is { } prevBlock)
                            prevBlock.Tainted = true;
                        TaintStack(stack);
                    }
                    break;
                }

                int instrPc = pc;
                visitedDepth[instrPc] = stack.Length;
                visitedTop[instrPc] = stack.Length > 0 ? stack[^1] : null;

                if (!ReadOpcode(data, codeEnd, little, ref pc, out int pcd))
                {
                    TaintStack(stack);
                    break;
                }

                if (pcd == 85) // PCD_BEGINPRINT
                {
                    if (!blocksByBeginPc.TryGetValue(instrPc, out var block))
                    {
                        block = new PrintBlock(instrPc);
                        blocksByBeginPc[instrPc] = block;
                    }
                    var next = new PrintBlock[stack.Length + 1];
                    if (stack.Length > 0)
                        Array.Copy(stack, next, stack.Length);
                    next[^1] = block;
                    stack = next;
                    continue;
                }

                if (pcd is 87 or 88 or 89 or 131 or 157 or 158 or 333 or 349 or 350)
                {
                    if (stack.Length > 0)
                    {
                        var top = stack[^1];
                        if (opOwner.TryGetValue(instrPc, out var prev))
                        {
                            if (prev != top)
                            {
                                prev.Tainted = true;
                                top.Tainted = true;
                            }
                        }
                        else
                        {
                            opOwner[instrPc] = top;
                            top.ContentOps.Add((instrPc, pcd));
                        }
                    }
                    continue;
                }

                // Char-array print opcodes stay on native ACSVM PrintBuf
                if (pcd is 273 or 274 or 275 or 353 or 354 or 355 or 378 or 379)
                {
                    if (stack.Length > 0)
                        stack[^1].Tainted = true;
                    continue;
                }

                if (pcd == 352) // PCD_SAVESTRING (StrParam) — natively drops PrintBuf, keep native
                {
                    if (stack.Length > 0)
                    {
                        stack[^1].Tainted = true;
                        stack = stack.Length == 1 ? Array.Empty<PrintBlock>() : stack[..^1];
                    }
                    continue;
                }

                if (pcd is 86 or 101 or 159 or 270) // EndPrint / EndPrintBold / MoreHudMessage / EndLog
                {
                    if (stack.Length > 0)
                    {
                        var top = stack[^1];
                        if (opOwner.TryGetValue(instrPc, out var prev))
                        {
                            if (prev != top)
                            {
                                prev.Tainted = true;
                                top.Tainted = true;
                            }
                        }
                        else
                        {
                            opOwner[instrPc] = top;
                            top.Terminators.Add((instrPc, pcd));
                        }
                        stack = stack.Length == 1 ? Array.Empty<PrintBlock>() : stack[..^1];
                    }
                    else if (opOwner.TryGetValue(instrPc, out var prev))
                    {
                        prev.Tainted = true;
                    }
                    continue;
                }

                // Never rewrite a print block that can suspend, delay, wait, return, or terminate mid-print
                if (stack.Length > 0 && pcd is 1 or 2 or 55 or 56 or 61 or 62 or 63 or 64 or 81 or 82 or 173 or 205 or 206 or 257 or 361 or 363)
                    TaintStack(stack);

                switchTargets.Clear();
                if (!AdvanceOperands(data, codeEnd, little, pcd, ref pc, out _, out int branchTarget, out bool isTerminator, null, switchTargets))
                {
                    TaintStack(stack);
                    break;
                }

                for (int i = 0; i < switchTargets.Count; i++)
                    PushTarget(switchTargets[i], stack);

                if (branchTarget >= codeStart && branchTarget < codeEnd)
                    PushTarget(branchTarget, stack);

                if (isTerminator)
                {
                    if (pcd != 52 && stack.Length > 0) // PCD_GOTO (52) continues at branchTarget
                        TaintStack(stack);
                    break;
                }
            }
        }

        foreach (var block in blocksByBeginPc.Values)
        {
            if (block.Tainted || block.Terminators.Count == 0)
                continue;

            copy ??= (byte[])data.Clone();
            WriteOpcode(copy, block.BeginPc, codeEnd, little, OpCsBeginPrint);

            for (int i = 0; i < block.ContentOps.Count; i++)
            {
                var (opPc, opPcd) = block.ContentOps[i];
                int mapped = opPcd switch
                {
                    87 => OpCsPrintString,
                    88 => OpCsPrintNumber,
                    89 => OpCsPrintChar,
                    157 => OpCsPrintFixed,
                    131 => OpCsPrintName,
                    158 => OpCsPrintLocale,
                    349 => OpCsPrintBinary,
                    350 => OpCsPrintHex,
                    333 => OpCsPrintBind,
                    _ => 0
                };
                if (mapped != 0)
                    WriteOpcode(copy, opPc, codeEnd, little, mapped);
            }

            for (int i = 0; i < block.Terminators.Count; i++)
            {
                var (termPc, termPcd) = block.Terminators[i];
                int mapped = termPcd switch
                {
                    86 => OpCsEndPrint,
                    101 => OpCsEndPrintBold,
                    159 => OpCsPrintHudMore,
                    270 => OpCsEndLog,
                    _ => 0
                };
                if (mapped != 0)
                    WriteOpcode(copy, termPc, codeEnd, little, mapped);
            }
        }
    }

    private static bool IsDeathOverlayScript(byte[] data, bool little, int codeStart, int codeEnd, int entryPc)
    {
        var visited = new bool[codeEnd];
        var worklist = new Stack<(int Pc, bool InHud, bool SawOpt, int OptDepth)>();
        worklist.Push((entryPc, false, false, 0));

        bool sawScreenFade = false;
        bool sawHudMessage = false;

        while (worklist.Count > 0)
        {
            int pc = worklist.Pop().Pc;
            while (pc >= codeStart && pc < codeEnd && !visited[pc])
            {
                visited[pc] = true;
                if (!ReadOpcode(data, codeEnd, little, ref pc, out int pcd))
                    break;

                if (pcd is 190 or 191) // PCD_FADETO / PCD_FADERANGE
                    sawScreenFade = true;
                else if (pcd is 159 or 161 or 162) // PCD_MOREHUDMESSAGE / PCD_ENDHUDMESSAGE / PCD_ENDHUDMESSAGEBOLD
                    sawHudMessage = true;

                if (sawScreenFade && sawHudMessage)
                    return true;

                if (!AdvanceOperands(data, codeEnd, little, pcd, ref pc, out _, out int branchTarget, out bool isTerminator, worklist))
                    break;

                if (branchTarget >= codeStart && branchTarget < codeEnd && !visited[branchTarget])
                    worklist.Push((branchTarget, false, false, 0));

                if (isTerminator)
                    break;
            }
        }

        return false;
    }

    private static bool TryGetLayout(byte[] data, out bool little, out int codeStart, out int codeEnd, out int chunkStart, out int chunkEnd)
    {
        little = false;
        codeStart = 8;
        codeEnd = 0;
        chunkStart = 0;
        chunkEnd = 0;

        if (data.Length < 16)
            return false;

        if (data[0] == (byte)'A' && data[1] == (byte)'C' && data[2] == (byte)'S' && data[3] == 0)
        {
            int dirOfs = BitConverter.ToInt32(data, 4);
            if (dirOfs < 16 || dirOfs > data.Length)
                return false;
            if (data[dirOfs - 4] != (byte)'A' || data[dirOfs - 3] != (byte)'C' || data[dirOfs - 2] != (byte)'S')
                return false;
            byte fmt = data[dirOfs - 1];
            if (fmt != (byte)'E' && fmt != (byte)'e')
                return false;

            little = fmt == (byte)'e';
            chunkStart = BitConverter.ToInt32(data, dirOfs - 8);
            chunkEnd = dirOfs - 8;
            codeEnd = chunkStart;
            return chunkStart >= 8 && chunkStart <= chunkEnd;
        }

        if (data[0] == (byte)'A' && data[1] == (byte)'C' && data[2] == (byte)'S' &&
            (data[3] == (byte)'E' || data[3] == (byte)'e'))
        {
            little = data[3] == (byte)'e';
            chunkStart = BitConverter.ToInt32(data, 4);
            chunkEnd = data.Length;
            codeEnd = chunkStart;

            // GDCC-compiled ACSE modules place bytecode inside a leading '\0\0\0\0' or '    ' chunk at chunkStart.
            if (chunkStart >= 8 && chunkStart + 8 <= chunkEnd)
            {
                uint firstChunkId = BitConverter.ToUInt32(data, chunkStart);
                if (firstChunkId == 0 || firstChunkId == MakeId(' ', ' ', ' ', ' '))
                {
                    int codeChunkSize = BitConverter.ToInt32(data, chunkStart + 4);
                    if (codeChunkSize > 0 && chunkStart + 8 + codeChunkSize <= chunkEnd)
                    {
                        codeStart = chunkStart + 8;
                        codeEnd = codeStart + codeChunkSize;
                        chunkStart = codeEnd;
                    }
                }
            }

            return chunkStart >= 8 && chunkStart <= chunkEnd;
        }

        return false;
    }

    private static void ParseChunks(byte[] data, bool little, int chunkStart, int chunkEnd, List<int> entryPoints, List<int>? deathEntryPoints, List<int> funcArgCounts, List<string>? scriptNames, ref byte[]? copy)
    {
        int p = chunkStart;
        while (p + 8 <= chunkEnd)
        {
            uint id = BitConverter.ToUInt32(data, p);
            int size = BitConverter.ToInt32(data, p + 4);
            if (size < 0 || p + 8 + size > chunkEnd)
                break;

            int body = p + 8;
            // 'SPTR': ACSe uses 8-byte entries (int16 num, byte type, byte argc, int32 addr);
            // ACSE uses 12-byte entries (int16 num, byte type, byte argc, int32 addr, int32 varCount).
            if (id == MakeId('S', 'P', 'T', 'R'))
            {
                int stride = (!little && size % 12 == 0) ? 12 : 8;
                for (int ofs = 0; ofs + stride <= size; ofs += stride)
                {
                    int addr = BitConverter.ToInt32(data, body + ofs + 4);
                    entryPoints.Add(addr);
                    if (deathEntryPoints != null && data[body + ofs + 2] == 3) // SCRIPT_TYPE_DEATH
                        deathEntryPoints.Add(addr);
                }
            }
            // 'SNAM': Named script table (int32 count, int32 offsets[count], NUL-terminated strings).
            else if (id == MakeId('S', 'N', 'A', 'M') && scriptNames != null && size >= 4)
            {
                ExtractSnamChunk(data, body, size, scriptNames);
            }
            // 'FUNC' (8 bytes per function: byte argCount, byte localCount, byte hasReturn, byte pad, int32 addr)
            else if (id == MakeId('F', 'U', 'N', 'C'))
            {
                for (int ofs = 0; ofs + 8 <= size; ofs += 8)
                {
                    funcArgCounts.Add(data[body + ofs]);
                    int addr = BitConverter.ToInt32(data, body + ofs + 4);
                    if (addr > 0)
                        entryPoints.Add(addr);
                }
            }
            // 'STRL': Unescape \c, \n, \r, \t in-place to work around HelionACS-native STRL escape corruption
            else if (id == MakeId('S', 'T', 'R', 'L') && size >= 12)
            {
                UnescapeStrlChunk(data, body, size, ref copy);
            }

            p += 8 + size;
        }
    }

    private static void ExtractSnamChunk(byte[] data, int body, int size, List<string> scriptNames)
    {
        int count = BitConverter.ToInt32(data, body);
        if (count <= 0 || 4 + (long)count * 4 > size)
            return;

        int chunkEnd = body + size;
        for (int i = 0; i < count; i++)
        {
            int rel = BitConverter.ToInt32(data, body + 4 + i * 4);
            int start = body + rel;
            if (rel < 4 + count * 4 || start >= chunkEnd)
                continue;

            int end = start;
            while (end < chunkEnd && data[end] != 0)
                end++;

            if (end > start)
                scriptNames.Add(System.Text.Encoding.UTF8.GetString(data, start, end - start));
        }
    }

    private static void UnescapeStrlChunk(byte[] data, int body, int size, ref byte[]? copy)
    {
        int count = BitConverter.ToInt32(data, body + 4);
        if (count <= 0 || 12 + (long)count * 4 > size)
            return;

        var offsets = new List<int>(count);
        for (int i = 0; i < count; i++)
        {
            int rel = BitConverter.ToInt32(data, body + 12 + i * 4);
            if (rel >= 12 + count * 4 && rel < size)
                offsets.Add(rel);
        }
        if (offsets.Count == 0)
            return;

        offsets.Sort();
        int chunkEnd = body + size;

        for (int i = 0; i < offsets.Count; i++)
        {
            if (i > 0 && offsets[i] == offsets[i - 1])
                continue;

            int start = body + offsets[i];
            int limit = (i + 1 < offsets.Count) ? body + offsets[i + 1] : chunkEnd;

            // Find original NUL terminator; skip if another string starts inside this string (tail sharing)
            int end = start;
            while (end < chunkEnd && data[end] != 0)
                end++;
            if (end >= limit)
                continue;

            // Quick check for \c, \n, \r, \t
            bool needsUnescape = false;
            for (int k = start; k + 1 < end; k++)
            {
                if (data[k] == (byte)'\\')
                {
                    byte next = data[k + 1];
                    if (next == (byte)'c' || next == (byte)'C' || next == (byte)'n' || next == (byte)'r' || next == (byte)'t')
                    {
                        needsUnescape = true;
                        break;
                    }
                    k++; // skip escaped second char (e.g. \\)
                }
            }
            if (!needsUnescape)
                continue;

            copy ??= (byte[])data.Clone();
            int dst = start;
            for (int k = start; k < end; k++)
            {
                if (data[k] == (byte)'\\' && k + 1 < end)
                {
                    byte next = data[k + 1];
                    if (next == (byte)'c' || next == (byte)'C')
                    {
                        copy[dst++] = 0x1C;
                        k++;
                        continue;
                    }
                    if (next == (byte)'n')
                    {
                        copy[dst++] = (byte)'\n';
                        k++;
                        continue;
                    }
                    if (next == (byte)'r')
                    {
                        copy[dst++] = (byte)'\r';
                        k++;
                        continue;
                    }
                    if (next == (byte)'t')
                    {
                        copy[dst++] = (byte)'\t';
                        k++;
                        continue;
                    }
                    // Preserve other escapes (including \\) verbatim
                    copy[dst++] = data[k];
                    copy[dst++] = next;
                    k++;
                    continue;
                }
                copy[dst++] = data[k];
            }

            while (dst <= end)
                copy[dst++] = 0;
        }
    }

    private static uint MakeId(char a, char b, char c, char d) =>
        (uint)a | ((uint)b << 8) | ((uint)c << 16) | ((uint)d << 24);

    private static bool ReadOpcode(byte[] data, int codeEnd, bool little, ref int pc, out int pcd)
    {
        pcd = 0;
        if (little)
        {
            if (pc >= codeEnd)
                return false;
            int b = data[pc++];
            if (b >= 240)
            {
                if (pc >= codeEnd)
                    return false;
                pcd = 240 + ((b - 240) << 8) + data[pc++];
            }
            else
            {
                pcd = b;
            }
            return true;
        }

        if (pc + 4 > codeEnd)
            return false;
        pcd = BitConverter.ToInt32(data, pc);
        pc += 4;
        return true;
    }

    private static bool ReadNextByte(byte[] data, int codeEnd, bool little, ref int pc, out int val)
    {
        if (little)
        {
            if (pc >= codeEnd) { val = 0; return false; }
            val = data[pc++];
            return true;
        }
        return ReadNextWord(data, codeEnd, ref pc, out val);
    }

    private static bool ReadNextShort(byte[] data, int codeEnd, bool little, ref int pc, out int val)
    {
        if (little)
        {
            if (pc + 2 > codeEnd) { val = 0; return false; }
            val = BitConverter.ToUInt16(data, pc);
            pc += 2;
            return true;
        }
        return ReadNextWord(data, codeEnd, ref pc, out val);
    }

    private static bool ReadNextWord(byte[] data, int codeEnd, ref int pc, out int val)
    {
        if (pc + 4 > codeEnd) { val = 0; return false; }
        val = BitConverter.ToInt32(data, pc);
        pc += 4;
        return true;
    }

    private static bool SkipBytes(int codeEnd, ref int pc, int count)
    {
        if (pc + count > codeEnd)
            return false;
        pc += count;
        return true;
    }

    private static bool AdvanceOperands(
        byte[] data,
        int codeEnd,
        bool little,
        int pcd,
        ref int pc,
        out int imm0,
        out int branchTarget,
        out bool isTerminator,
        Stack<(int Pc, bool InHud, bool SawOpt, int OptDepth)>? worklist,
        List<int>? switchTargets = null)
    {
        imm0 = 0;
        branchTarget = -1;
        isTerminator = false;

        switch (pcd)
        {
            // Terminators (no operands)
            case 1:   // PCD_TERMINATE
            case 2:   // PCD_SUSPEND
            case 81:  // PCD_RESTART
            case 205: // PCD_RETURNVOID
            case 206: // PCD_RETURNVAL
            case 257: // PCD_GOTOSTACK (legacy)
            case 363: // PCD_GOTOSTACK
                isTerminator = pcd != 2; // SUSPEND continues after resume
                return true;

            // Unconditional jump (1 word)
            case 52: // PCD_GOTO
                if (!ReadNextWord(data, codeEnd, ref pc, out branchTarget)) return false;
                isTerminator = true;
                return true;

            // Conditional jumps (1 word)
            case 53: // PCD_IFGOTO
            case 79: // PCD_IFNOTGOTO
                return ReadNextWord(data, codeEnd, ref pc, out branchTarget);

            // Switch case (2 words: value, target)
            case 84: // PCD_CASEGOTO
                if (!SkipBytes(codeEnd, ref pc, 4)) return false;
                return ReadNextWord(data, codeEnd, ref pc, out branchTarget);

            // Sorted switch table (4-byte aligned, count + count * 8 bytes)
            case 256: // PCD_CASEGOTOSORTED
            {
                pc = (pc + 3) & ~3;
                if (!ReadNextWord(data, codeEnd, ref pc, out int numCases)) return false;
                if (numCases < 0 || pc + numCases * 8 > codeEnd) return false;
                for (int i = 0; i < numCases; i++)
                {
                    int target = BitConverter.ToInt32(data, pc + i * 8 + 4);
                    if (target >= 8 && target < codeEnd)
                    {
                        worklist?.Push((target, false, false, 0));
                        switchTargets?.Add(target);
                    }
                }
                pc += numCases * 8;
                return true;
            }

            // 1 word immediate
            case 3:   // PCD_PUSHNUMBER
            case 56:  // PCD_DELAYDIRECT
            case 62:  // PCD_TAGWAITDIRECT
            case 64:  // PCD_POLYWAITDIRECT
            case 82:  // PCD_SCRIPTWAITDIRECT
            case 139: // PCD_SETGRAVITYDIRECT
            case 141: // PCD_SETAIRCONTROLDIRECT
            case 148: // PCD_CHECKINVENTORYDIRECT
            case 166: // PCD_SETFONTDIRECT
            case 381: // PCD_LSPEC5EX
            case 382: // PCD_LSPEC5EXRESULT
                return ReadNextWord(data, codeEnd, ref pc, out imm0);

            // 2 word immediates
            case 58:  // PCD_RANDOMDIRECT
            case 60:  // PCD_THINGCOUNTDIRECT
            case 66:  // PCD_CHANGEFLOORDIRECT
            case 68:  // PCD_CHANGECEILINGDIRECT
            case 144: // PCD_GIVEINVENTORYDIRECT
            case 146: // PCD_TAKEINVENTORYDIRECT
                return SkipBytes(codeEnd, ref pc, 8);

            // 3 word immediates
            case 133: // PCD_CONSOLECOMMANDDIRECT
            case 154: // PCD_SETMUSICDIRECT
            case 156: // PCD_LOCALSETMUSICDIRECT
                return SkipBytes(codeEnd, ref pc, 12);

            // 4 word immediates
            case 152: // PCD_SPAWNSPOTDIRECT
                return SkipBytes(codeEnd, ref pc, 16);

            // 6 word immediates
            case 150: // PCD_SPAWNDIRECT
                return SkipBytes(codeEnd, ref pc, 24);

            // NEXTBYTE + N words (LSPEC1..5DIRECT)
            case 9:  // PCD_LSPEC1DIRECT
                return ReadNextByte(data, codeEnd, little, ref pc, out _) && SkipBytes(codeEnd, ref pc, 4);
            case 10: // PCD_LSPEC2DIRECT
                return ReadNextByte(data, codeEnd, little, ref pc, out _) && SkipBytes(codeEnd, ref pc, 8);
            case 11: // PCD_LSPEC3DIRECT
                return ReadNextByte(data, codeEnd, little, ref pc, out _) && SkipBytes(codeEnd, ref pc, 12);
            case 12: // PCD_LSPEC4DIRECT
                return ReadNextByte(data, codeEnd, little, ref pc, out _) && SkipBytes(codeEnd, ref pc, 16);
            case 13: // PCD_LSPEC5DIRECT
                return ReadNextByte(data, codeEnd, little, ref pc, out _) && SkipBytes(codeEnd, ref pc, 20);

            // Always raw byte immediates (even in ACSE, per ZDoom p_acs.cpp)
            case 167: // PCD_PUSHBYTE
            case 173: // PCD_DELAYDIRECTB
                return SkipBytes(codeEnd, ref pc, 1);
            case 168: // PCD_LSPEC1DIRECTB
            case 174: // PCD_RANDOMDIRECTB
            case 176: // PCD_PUSH2BYTES
                return SkipBytes(codeEnd, ref pc, 2);
            case 169: // PCD_LSPEC2DIRECTB
            case 177: // PCD_PUSH3BYTES
                return SkipBytes(codeEnd, ref pc, 3);
            case 170: // PCD_LSPEC3DIRECTB
            case 178: // PCD_PUSH4BYTES
                return SkipBytes(codeEnd, ref pc, 4);
            case 171: // PCD_LSPEC4DIRECTB
            case 179: // PCD_PUSH5BYTES
                return SkipBytes(codeEnd, ref pc, 5);
            case 172: // PCD_LSPEC5DIRECTB
                return SkipBytes(codeEnd, ref pc, 6);
            case 175: // PCD_PUSHBYTES
                if (pc >= codeEnd) return false;
                imm0 = data[pc++];
                return SkipBytes(codeEnd, ref pc, imm0);

            // PCD_CALLFUNC: NEXTBYTE argCount + NEXTSHORT funcIndex
            case 351:
                if (!ReadNextByte(data, codeEnd, little, ref pc, out imm0)) return false;
                return ReadNextShort(data, codeEnd, little, ref pc, out _);

            // 1 NEXTBYTE immediate
            case >= 4 and <= 8:     // PCD_LSPEC1..5
            case >= 25 and <= 51:   // Script/Map/World var ops
            case >= 181 and <= 189: // Global var ops
            case 203:               // PCD_CALL
            case 204:               // PCD_CALLDISCARD
            case >= 207 and <= 215: // Map array ops
            case >= 226 and <= 243: // World/Global array ops
            case 263:               // PCD_LSPEC5RESULT
            case >= 291 and <= 325: // Bitwise/shift var & array ops
            case 359:               // PCD_PUSHFUNCTION
            case >= 364 and <= 377: // Script array ops
                return ReadNextByte(data, codeEnd, little, ref pc, out imm0);

            default:
                return true;
        }
    }

    private static int GetStackDelta(int pcd, int imm0, List<int> funcArgCounts)
    {
        return pcd switch
        {
            // Push 1
            3 or 28 or 29 or 30 or 80 or 90 or 91 or 92 or 93 or 120 or 121 or 122 or 135 or
            148 or 167 or 174 or 182 or 216 or 247 or 248 or 250 or 251 or 258 or 264 or 359 => 1,

            // Push multiple bytes
            175 => imm0,
            176 => 2,
            177 => 3,
            178 => 4,
            179 => 5,

            // Pop 1 (no push)
            54 => -1, // PCD_DROP

            // Binary ops (pop 2, push 1 => -1)
            (>= 14 and <= 22) or 57 or (>= 71 and <= 78) or 136 or 137 or 222 or 246 or 287 or 326 or 347 => -1,

            // Call user function (pop argCount, push 1)
            203 => (imm0 >= 0 && imm0 < funcArgCounts.Count) ? 1 - funcArgCounts[imm0] : 0,

            // Call extension function (pop argCount, push 1)
            351 => 1 - imm0,

            // Unary / 1-in-1-out / in-place ops (0)
            _ => 0
        };
    }
}
