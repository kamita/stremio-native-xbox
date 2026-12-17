using System;
using System.Collections.Generic;
using System.Text;

namespace StremioCommunity.Core
{
    /// <summary>
    /// QR Code encoder (Byte mode, ECC level L, versions 1-40). Self-contained - no external
    /// packages. Faithful port of the well-tested Nayuki reference implementation
    /// (https://github.com/nayuki/QR-code-generator, c/qr-code-generator).
    /// Output is a square <c>bool[,]</c> matrix indexed [row, col]; <c>true</c> = dark module.
    /// </summary>
    public static class QRCode
    {
        // [ecl 0..3 = L,M,Q,H][version 0..40 (index 0 = padding, illegal)]. Source: nayuki qrcodegen.
        private static readonly int[][] EccCodewordsPerBlock =
        {
            new[] { -1,  7, 10, 15, 20, 26, 18, 20, 24, 30, 18, 20, 24, 26, 30, 22, 24, 28, 30, 28, 28, 28, 28, 30, 30, 26, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30 },  // L
            new[] { -1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26, 30, 22, 22, 24, 24, 28, 28, 26, 26, 26, 26, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28 },  // M
            new[] { -1, 13, 22, 18, 26, 18, 24, 18, 22, 20, 24, 28, 26, 24, 20, 30, 24, 28, 28, 26, 30, 28, 30, 30, 30, 30, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30 },  // Q
            new[] { -1, 17, 28, 22, 16, 22, 28, 26, 26, 24, 28, 24, 28, 22, 24, 24, 30, 28, 28, 26, 28, 30, 24, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30 },  // H
        };

        // [ecl 0..3 = L,M,Q,H][version 0..40].
        private static readonly int[][] NumBlocks =
        {
            new[] { -1,  1,  1,  1,  1,  1,  2,  2,  2,  2,  4,  4,  4,  4,  4,  6,  6,  6,  6,  7,  8,  8,  9,  9, 10, 12, 12, 12, 13, 14, 15, 16, 17, 18, 19, 19, 20, 21, 22, 24, 25 },  // L
            new[] { -1,  1,  1,  1,  2,  2,  4,  4,  4,  5,  5,  5,  8,  9,  9, 10, 10, 11, 13, 14, 16, 17, 17, 18, 20, 21, 23, 25, 26, 28, 29, 31, 33, 35, 37, 38, 40, 43, 45, 47, 49 },  // M
            new[] { -1,  1,  1,  2,  2,  4,  4,  6,  6,  8,  8,  8, 10, 12, 16, 12, 17, 16, 18, 21, 20, 23, 23, 25, 27, 29, 34, 34, 35, 38, 40, 43, 45, 48, 51, 53, 56, 59, 62, 65, 68 },  // Q
            new[] { -1,  1,  1,  2,  4,  4,  4,  5,  6,  8,  8, 11, 11, 16, 16, 18, 16, 19, 21, 25, 25, 25, 34, 30, 32, 35, 37, 40, 42, 45, 48, 51, 54, 57, 60, 63, 66, 70, 74, 77, 81 },  // H
        };

        /// <summary>
        /// Encodes <paramref name="text"/> (UTF-8) as a QR code matrix in byte mode, ECC L.
        /// Picks the smallest version (1-40) that fits the content.
        /// </summary>
        public static bool[,] Encode(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text ?? string.Empty);

            var version = 1;
            while (GetNumDataCodewords(version, 0) * 8 < 4 + 8 + bytes.Length * 8)
            {
                version++;
                if (version > 40)
                {
                    throw new ArgumentException("Text is too long for a QR code (versions 1-40)");
                }
            }

            // Bit buffer, MSB-first.
            var bits = new List<int>();
            AppendBits(0b0100, 4, bits);            // mode: byte
            AppendBits(bytes.Length, 8, bits);       // byte count (v1-9 uses 8 bits)
            foreach (var b in bytes)
            {
                AppendBits(b, 8, bits);
            }

            AppendBits(0, 4, bits);                  // terminator
            while (bits.Count % 8 != 0)
            {
                AppendBits(0, 1, bits);
            }

            var padBytes = new[] { 0xEC, 0x11 };
            var padIdx = 0;
            var capacity = GetNumDataCodewords(version, 0) * 8;
            while (bits.Count < capacity)
            {
                AppendBits(padBytes[padIdx], 8, bits);
                padIdx ^= 1;
            }

            var codewords = new byte[bits.Count / 8];
            for (var i = 0; i < bits.Count; i++)
            {
                codewords[i / 8] = (byte)(codewords[i / 8] << 1 | bits[i]);
            }

            return MakeQrCode(version, 0, codewords, -1);
        }

        private static int GetNumDataCodewords(int version, int ecl)
        {
            var numBlocks = NumBlocks[ecl][version];
            var blockEccLen = EccCodewordsPerBlock[ecl][version];
            var totalCodewords = GetNumRawDataModules(version) / 8;
            return totalCodewords - numBlocks * blockEccLen;
        }

        // Total data modules (bits) in the symbol, before ECC (nayuki getNumRawDataModules).
        private static int GetNumRawDataModules(int version)
        {
            var result = (16 * version + 128) * version + 64;
            if (version >= 2)
            {
                var numAlign = version / 7 + 2;
                result -= (25 * numAlign - 10) * numAlign - 55;
                if (version >= 7)
                {
                    result -= 36;
                }
            }

            return result;
        }

        // ECC index in the QR format-info spec: L=1, M=0, Q=3, H=2 (not 0-based as the array does).
        private static readonly int[] EclFormatTable = { 1, 0, 3, 2 };

        private static int EclToFormatIndex(int ecl)
        {
            return EclFormatTable[ecl];
        }

        private static bool[,] MakeQrCode(int version, int ecl, byte[] data, int forcedMask)
        {
            var size = version * 4 + 17;
            var modules = new bool[size, size];
            var isFunction = new bool[size, size];

            void MarkFunction(int x, int y)
            {
                if (x >= 0 && x < size && y >= 0 && y < size)
                {
                    isFunction[y, x] = true;
                }
            }

            // ---- Function patterns (all drawn, format areas reserved) ---------------------
            // Exact areas from Nayuki initializeFunctionModules
            for (var i = 0; i < size; i++)
            {
                MarkFunction(6, i);  // timing col
                MarkFunction(i, 6);  // timing row
            }

            // 3 finder areas (9×9, 8×9, 9×8) including separators
            for (var dy = 0; dy <= 8; dy++)
                for (var dx = 0; dx <= 8; dx++)
                    MarkFunction(dx, dy);                              // top-left
            for (var dy = 0; dy <= 8; dy++)
                for (var dx = size - 8; dx <= size - 1; dx++)
                    MarkFunction(dx, dy);                              // top-right
            for (var dy = size - 8; dy <= size - 1; dy++)
                for (var dx = 0; dx <= 8; dx++)
                    MarkFunction(dx, dy);                              // bottom-left

            var alignCoords = GetAlignmentPositions(version);
            var numAlign = alignCoords.Length;
            for (var i = 0; i < numAlign; i++)
            {
                for (var j = 0; j < numAlign; j++)
                {
                    if ((i == 0 && j == 0) || (i == 0 && j == numAlign - 1) || (i == numAlign - 1 && j == 0))
                    {
                        continue; // collides with a finder
                    }

                    for (var dy = -2; dy <= 2; dy++)
                    {
                        for (var dx = -2; dx <= 2; dx++)
                        {
                            MarkFunction(alignCoords[i] + dx, alignCoords[j] + dy);
                        }
                    }
                }
            }

            // Format-info areas (both copies) + the dark module are function modules too.
            for (var i = 0; i <= 8; i++)
            {
                MarkFunction(i, 8);
                MarkFunction(8, i);
            }

            for (var i = 0; i < 8; i++)
            {
                MarkFunction(size - 1 - i, 8);
            }

            for (var i = 8; i < 15; i++)
            {
                MarkFunction(8, size - 15 + i);
            }

            MarkFunction(8, size - 8);

            // ---- Reed-Solomon ECC + interleave (nayuki addEccAndInterleave) ---------------
            var numBlocks = NumBlocks[ecl][version];
            var blockEccLen = EccCodewordsPerBlock[ecl][version];
            var rawCodewords = GetNumRawDataModules(version) / 8;
            var numShortBlocks = numBlocks - rawCodewords % numBlocks;
            var shortBlockDataLen = rawCodewords / numBlocks - blockEccLen;
            var dataLen = rawCodewords - numBlocks * blockEccLen;
            var rsDiv = GetReedSolomonDivisor(blockEccLen);
            var interleaved = new byte[rawCodewords];
            var srcPos = 0;

            for (var i = 0; i < numBlocks; i++)
            {
                var datLen = shortBlockDataLen + (i < numShortBlocks ? 0 : 1);
                var blockCopy = new byte[datLen];
                Array.Copy(data, srcPos, blockCopy, 0, datLen);
                var rem = RemRemainder(blockCopy, datLen, rsDiv);
                for (var j = 0; j < datLen; j++)
                {
                    var k = i + j * numBlocks;
                    if (j == shortBlockDataLen)
                    {
                        k -= numShortBlocks;
                    }

                    interleaved[k] = data[srcPos + j];
                }

                for (var j = 0; j < blockEccLen; j++)
                {
                    interleaved[dataLen + i + j * numBlocks] = rem[j];
                }

                srcPos += datLen;
            }

            // ---- Zigzag placement, skipping function modules ------------------------------
            var bitIdx = 0;
            for (var right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6)
                {
                    right = 5;
                }

                for (var vert = 0; vert < size; vert++)
                {
                    for (var j = 0; j < 2; j++)
                    {
                        var x = right - j;
                        var upward = ((right + 1) & 2) == 0;
                        var y = upward ? size - 1 - vert : vert;
                        if (!isFunction[y, x] && bitIdx < interleaved.Length * 8)
                        {
                            modules[y, x] = GetBit(interleaved[bitIdx / 8], 7 - (bitIdx % 8));
                            bitIdx++;
                        }
                    }
                }
            }

            // ---- Draw the light/dark function modules (data cells are already placed) ------
            // Timing patterns: dark where index is even.
            for (var i = 0; i < size; i++)
            {
                modules[6, i] = i % 2 == 0;
                modules[i, 6] = i % 2 == 0;
            }

            // Finder patterns (with their light separators).
            DrawFinderPattern(3, 3, modules);
            DrawFinderPattern(size - 4, 3, modules);
            DrawFinderPattern(3, size - 4, modules);

            // Alignment patterns (5x5 ring: dark, light, dark center).
            for (var i = 0; i < numAlign; i++)
            {
                for (var j = 0; j < numAlign; j++)
                {
                    if ((i == 0 && j == 0) || (i == 0 && j == numAlign - 1) || (i == numAlign - 1 && j == 0))
                    {
                        continue;
                    }

                    DrawAlignmentPattern(alignCoords[i], alignCoords[j], modules);
                }
            }

            // Dark module.
            modules[size - 8, 8] = true;

            // ---- Masking: forced mask, or auto-select the lowest penalty
            var bestMask = forcedMask >= 0 ? forcedMask : 0;
            if (forcedMask < 0)
            {
                var bestScore = int.MaxValue;
                for (var mask = 0; mask < 8; mask++)
                {
                    ApplyMask(mask, modules, isFunction);
                    DrawFormatBits(EclToFormatIndex(ecl), mask, modules);
                    var penalty = GetPenaltyScore(modules, isFunction);
                    if (penalty < bestScore)
                    {
                        bestScore = penalty;
                        bestMask = mask;
                    }

                    ApplyMask(mask, modules, isFunction); // XOR undoes the mask
                }
            }

            ApplyMask(bestMask, modules, isFunction);
            DrawFormatBits(EclToFormatIndex(ecl), bestMask, modules);
            return modules;
        }

        // Draws the 15 format bits for the given ECC/format index and mask (nayuki drawFormatBits).
        private static void DrawFormatBits(int formatEcl, int mask, bool[,] modules)
        {
            var size = modules.GetLength(0);
            var data = formatEcl << 3 | mask;
            var rem = data;
            for (var i = 0; i < 10; i++)
            {
                rem = (rem << 1) ^ ((rem >> 9) * 0x537);
            }

            var bits = (data << 10 | rem) ^ 0x5412;

            // First copy (x = column, y = row; modules[y, x] = modules[row, col]).
            //   i=0..5:  x=8,   y=i      → modules[i, 8]
            //   bit 6:   x=8,   y=7      → modules[7, 8]
            //   bit 7:   x=8,   y=8      → modules[8, 8]
            //   bit 8:   x=7,   y=8      → modules[8, 7]
            //   i=9..14: x=14-i, y=8      → modules[8, 14-i]
            for (var i = 0; i <= 5; i++) modules[i, 8] = GetBit(bits, i);
            modules[7, 8] = GetBit(bits, 6);
            modules[8, 8] = GetBit(bits, 7);
            modules[8, 7] = GetBit(bits, 8);
            for (var i = 9; i < 15; i++) modules[8, 14 - i] = GetBit(bits, i);

            // Second copy.
            //   i=0..7:  x=size-1-i, y=8       → modules[8, size-1-i]
            //   i=8..14: x=8,  y=size-15+i    → modules[size-15+i, 8]
            //   dark:    x=8,  y=size-8        → modules[size-8, 8]
            for (var i = 0; i < 8; i++) modules[8, size - 1 - i] = GetBit(bits, i);
            for (var i = 8; i < 15; i++) modules[size - 15 + i, 8] = GetBit(bits, i);
            modules[size - 8, 8] = true; // always dark
        }

        private static void DrawFinderPattern(int cx, int cy, bool[,] modules)
        {
            for (var dy = -4; dy <= 4; dy++)
            {
                for (var dx = -4; dx <= 4; dx++)
                {
                    var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    var x = cx + dx;
                    var y = cy + dy;
                    if (x >= 0 && x < modules.GetLength(1) && y >= 0 && y < modules.GetLength(0))
                    {
                        modules[y, x] = dist != 2 && dist != 4;
                    }
                }
            }
        }

        private static void DrawAlignmentPattern(int cx, int cy, bool[,] modules)
        {
            for (var dy = -2; dy <= 2; dy++)
            {
                for (var dx = -2; dx <= 2; dx++)
                {
                    var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    modules[cy + dy, cx + dx] = dist != 1;
                }
            }
        }

        private static int[] GetAlignmentPositions(int version)
        {
            if (version == 1)
            {
                return new int[0];
            }

            var numAlign = version / 7 + 2;
            var step = (version * 8 + numAlign * 3 + 5) / (numAlign * 4 - 4) * 2;
            var result = new int[numAlign];
            result[0] = 6;
            int pos = version * 4 + 10;
            for (var i = numAlign - 1; i >= 1; i--, pos -= step)
            {
                result[i] = pos;
            }

            return result;
        }

        private static void AppendBits(int val, int len, List<int> bb)
        {
            for (var i = len - 1; i >= 0; i--)
            {
                bb.Add((val >> i) & 1);
            }
        }

        private static bool GetBit(int x, int i)
        {
            return ((x >> i) & 1) != 0;
        }

        private static int[] GetReedSolomonDivisor(int degree)
        {
            var result = new int[degree];
            result[degree - 1] = 1;
            var root = 1;
            for (var i = 0; i < degree; i++)
            {
                for (var j = 0; j < result.Length; j++)
                {
                    result[j] = MulMod(result[j], root);
                    if (j + 1 < result.Length)
                    {
                        result[j] ^= result[j + 1];
                    }
                }

                root = MulMod(root, 0x02);
            }

            return result;
        }

        // Russian peasant multiplication in GF(2^8) with reduction polynomial 0x11D.
        // z is masked to 8 bits after every step to prevent overflow (matches C uint8_t wrap-around).
        private static int MulMod(int x, int y)
        {
            x &= 0xFF;
            int z = 0;
            for (var i = 7; i >= 0; i--)
            {
                z = ((z << 1) & 0xFF) ^ ((z >> 7) * 0x11D);
                z &= 0xFF;
                z ^= ((y >> i) & 1) * x;
                z &= 0xFF;
            }

            return z & 0xFF;
        }

        private static int NumLeadingZeros(int x)
        {
            if (x == 0)
            {
                return 32;
            }

            var n = 0;
            if ((x & 0xFFFF0000) == 0) { n += 16; x <<= 16; }
            if ((x & 0xFF000000) == 0) { n += 8; x <<= 8; }
            if ((x & 0xF0000000) == 0) { n += 4; x <<= 4; }
            if ((x & 0xC0000000) == 0) { n += 2; x <<= 2; }
            if ((x & 0x80000000) == 0) { n += 1; }
            return n;
        }

        // Polynomial long division in GF(2^8) / 0x11D. Returns the degree-byte remainder as a
        // byte array (byte 0 = highest degree coefficient, matching nayuki's storage layout).
        private static byte[] RemRemainder(byte[] data, int dataLen, int[] div)
        {
            byte[] result = new byte[div.Length];
            for (var i = 0; i < dataLen; i++)
            {
                var factor = (byte)(data[i] ^ result[0]);
                for (var j = 0; j < result.Length - 1; j++)
                {
                    result[j] = result[j + 1];
                }

                result[result.Length - 1] = 0;
                for (var j = 0; j < div.Length; j++)
                {
                    result[j] = (byte)(result[j] ^ MulMod(div[j], factor));
                }
            }

            return result;
        }

        private static void ApplyMask(int mask, bool[,] modules, bool[,] isFunction)
        {
            var size = modules.GetLength(0);
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    if (isFunction[y, x]) continue;
                    bool inv;
                    switch (mask)
                    {
                        case 0: inv = (x + y) % 2 == 0; break;
                        case 1: inv = y % 2 == 0; break;
                        case 2: inv = x % 3 == 0; break;
                        case 3: inv = (x + y) % 3 == 0; break;
                        case 4: inv = (x / 3 + y / 2) % 2 == 0; break;
                        case 5: inv = x * y % 2 + x * y % 3 == 0; break;
                        case 6: inv = (x * y % 2 + x * y % 3) % 2 == 0; break;
                        default: inv = ((x + y) % 2 + x * y % 3) % 2 == 0; break;
                    }

                    modules[y, x] ^= inv;
                }
            }
        }

        // Exact port of Nayuki's getPenaltyScore (PENALTY_N1=3, N2=3, N3=40, N4=10).
        private static int GetPenaltyScore(bool[,] modules, bool[,] isFunction)
        {
            const int N1 = 3, N2 = 3, N3 = 40, N4 = 10;
            var size = modules.GetLength(0);
            var result = 0;

            // Rules 1+3: adjacent runs and finder-like patterns, in one pass per row/col.
            for (var y = 0; y < size; y++)
            {
                var runColor = false;
                var runLen = 0;
                var history = new int[7];
                for (var x = 0; x < size; x++)
                {
                    if (modules[y, x] == runColor)
                    {
                        runLen++;
                        if (runLen == 5) result += N1;
                        else if (runLen > 5) result++;
                    }
                    else
                    {
                        AddRunHistory(runLen, history, size);
                        if (!runColor) result += CountFinderPatterns(history, size) * N3;
                        runColor = modules[y, x];
                        runLen = 1;
                    }
                }
                result += TerminateRun(runColor, runLen, history, size) * N3;
            }

            for (var x = 0; x < size; x++)
            {
                var runColor = false;
                var runLen = 0;
                var history = new int[7];
                for (var y = 0; y < size; y++)
                {
                    if (modules[y, x] == runColor)
                    {
                        runLen++;
                        if (runLen == 5) result += N1;
                        else if (runLen > 5) result++;
                    }
                    else
                    {
                        AddRunHistory(runLen, history, size);
                        if (!runColor) result += CountFinderPatterns(history, size) * N3;
                        runColor = modules[y, x];
                        runLen = 1;
                    }
                }
                result += TerminateRun(runColor, runLen, history, size) * N3;
            }

            // Rule 2: 2x2 blocks of same color.
            for (var y = 0; y < size - 1; y++)
                for (var x = 0; x < size - 1; x++)
                {
                    var c = modules[y, x];
                    if (c == modules[y, x + 1] && c == modules[y + 1, x] && c == modules[y + 1, x + 1])
                        result += N2;
                }

            // Rule 4: dark/light balance.
            var dark = 0;
            for (var y = 0; y < size; y++)
                for (var x = 0; x < size; x++)
                    if (modules[y, x]) dark++;
            var total = size * size;
            var k = (Math.Abs(dark * 20 - total * 10) + total - 1) / total - 1;
            result += k * N4;

            return result;
        }

        private static int CountFinderPatterns(int[] h, int qrSize)
        {
            var n = h[1];
            var core = n > 0 && h[2] == n && h[3] == n * 3 && h[4] == n && h[5] == n;
            return (core && h[0] >= n * 4 && h[6] >= n ? 1 : 0)
                 + (core && h[6] >= n * 4 && h[0] >= n ? 1 : 0);
        }

        private static int TerminateRun(bool curColor, int curLen, int[] h, int qrSize)
        {
            if (curColor)
            {
                AddRunHistory(curLen, h, qrSize);
                curLen = 0;
            }
            curLen += qrSize;
            AddRunHistory(curLen, h, qrSize);
            return CountFinderPatterns(h, qrSize);
        }

        private static void AddRunHistory(int len, int[] h, int qrSize)
        {
            if (h[0] == 0) len += qrSize;
            for (var i = 6; i > 0; i--) h[i] = h[i - 1];
            h[0] = len;
        }
    }
}