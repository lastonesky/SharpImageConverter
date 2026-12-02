using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace SharpImageConverter.Formats.Gif;

/// <summary>
/// 高质量颜色量化器，实现 Wu's Color Quantizer 算法并支持极限优化后的 Floyd-Steinberg 抖动。
/// </summary>
public sealed class Quantizer : IDisposable
{
    private const int BITS = 5;
    private const int SIZE = 33; // 2^5 + 1
    private const int MaxColors = 256;
    private const int HistogramVolume = SIZE * SIZE * SIZE;
    /// <summary>误差按 1/16 缩放：除以 16 与乘 0.0625f 在同一浮点语义下结果完全一致。</summary>
    private const float InvSixteen = 0.0625f;

    /// <summary>
    /// 低于该像素数时直方图走单线程：并行的固定开销（每个 worker 从 ArrayPool 租借并清零
    /// 5 个 35,937 元直方图，再把它们全量串行合并回主直方图）超过并行本身省下的扫描时间。
    /// 该开销随线程数增长，所以阈值也随核数抬高 —— 实测（--gif-bench 15 取中位数）
    /// 交叉点：4 核约 0.5 MP、8 核约 1.05 MP、24 核约 1.6 MP。
    /// 小图收益显著：512×512 −41%、800×600 −28%、1280×720 −17%（24 核）。
    /// </summary>
    private static readonly int HistogramParallelPixelThreshold =
        60_000 * Environment.ProcessorCount + 300_000;

    private readonly long[] _vwt;
    private readonly long[] _vmr;
    private readonly long[] _vmg;
    private readonly long[] _vmb;
    private readonly double[] _m2;

    /// <summary>
    /// 本次量化的调色板颜色数上限（1..256）。
    /// </summary>
    /// <remarks>
    /// 默认 <see cref="MaxColors"/>。需要给透明索引预留槽位时必须降到 255：
    /// GIF 的调色板最多 256 项，而带透明的编码要用掉 1 项（索引 0）放透明色。
    /// </remarks>
    private int _maxColors = MaxColors;

    private struct Box
    {
        public int r0, r1;
        public int g0, g1;
        public int b0, b1;
        public int vol;
    }

    /// <summary>
    /// 执行 Quantizer 操作。
    /// </summary>
    public Quantizer()
    {
        _vwt = ArrayPool<long>.Shared.Rent(HistogramVolume);
        _vmr = ArrayPool<long>.Shared.Rent(HistogramVolume);
        _vmg = ArrayPool<long>.Shared.Rent(HistogramVolume);
        _vmb = ArrayPool<long>.Shared.Rent(HistogramVolume);
        _m2 = ArrayPool<double>.Shared.Rent(HistogramVolume);
    }

    /// <summary>
    /// 对图像进行高质量量化，生成 256 色调色板并支持抖动处理。
    /// </summary>
    /// <param name="pixels">原始 RGB 像素数据</param>
    /// <param name="width">宽度</param>
    /// <param name="height">高度</param>
    /// <param name="enableDithering">是否启用 Floyd-Steinberg 抖动</param>
    /// <returns>调色板与像素索引</returns>
    public static (byte[] Palette, byte[] Indices) Quantize(byte[] pixels, int width, int height, bool enableDithering = true)
    {
        return Quantize(pixels.AsSpan(), width, height, enableDithering, MaxColors);
    }

    /// <summary>
    /// 对图像进行高质量量化，生成调色板并支持抖动处理。
    /// </summary>
    /// <param name="maxColors">调色板颜色数上限（1..256）。默认 256；需要给透明索引预留槽位时传 255。</param>
    public static (byte[] Palette, byte[] Indices) Quantize(byte[] pixels, int width, int height, bool enableDithering, int maxColors)
    {
        return Quantize(pixels.AsSpan(), width, height, enableDithering, maxColors);
    }

    /// <summary>
    /// 对图像进行高质量量化（ReadOnlySpan 重载，适合 NativeBufferOwner 等非托管源）。
    /// </summary>
    public static (byte[] Palette, byte[] Indices) Quantize(ReadOnlySpan<byte> pixels, int width, int height, bool enableDithering = true)
    {
        return Quantize(pixels, width, height, enableDithering, MaxColors);
    }

    /// <summary>
    /// 对图像进行高质量量化（ReadOnlySpan 重载，适合 NativeBufferOwner 等非托管源）。
    /// </summary>
    /// <param name="maxColors">调色板颜色数上限（1..256）。默认 256；需要给透明索引预留槽位时传 255。</param>
    public static (byte[] Palette, byte[] Indices) Quantize(ReadOnlySpan<byte> pixels, int width, int height, bool enableDithering, int maxColors)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxColors, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxColors, MaxColors);
        using var q = new Quantizer { _maxColors = maxColors };
        return q.QuantizeInternal(pixels, width, height, enableDithering);
    }

    private unsafe (byte[] Palette, byte[] Indices) QuantizeInternal(ReadOnlySpan<byte> pixels, int width, int height, bool enableDithering)
    {
        fixed (byte* pPixels = &MemoryMarshal.GetReference(pixels))
        {
            return QuantizeInternalPtr(pPixels, pixels.Length, width, height, enableDithering);
        }
    }

    private unsafe (byte[] Palette, byte[] Indices) QuantizeInternalPtr(byte* pixels, int pixelLength, int width, int height, bool enableDithering)
    {
        BuildHistogram(pixels, pixelLength);
        CalculateMoments();

        Box[] cube = new Box[MaxColors];
        cube[0].r0 = cube[0].g0 = cube[0].b0 = 0;
        cube[0].r1 = cube[0].g1 = cube[0].b1 = SIZE - 1;

        double[] vv = new double[MaxColors];
        int next = 0;
        int actualK = 1;
        // 上限取 _maxColors：每次成功分裂使颜色数 +1，所以循环到 i == _maxColors - 1 就够了。
        for (int i = 1; i < _maxColors; i++)
        {
            if (Split(ref cube[next], ref cube[i]))
            {
                vv[next] = cube[next].vol > 1 ? Variance(ref cube[next]) : 0;
                vv[i] = cube[i].vol > 1 ? Variance(ref cube[i]) : 0;
            }
            else
            {
                vv[next] = 0;
                i--;
            }
            next = 0;
            double temp = vv[0];
            for (int j = 1; j <= i; j++)
            {
                if (vv[j] > temp)
                {
                    temp = vv[j];
                    next = j;
                }
            }
            if (temp <= 0) { actualK = i + 1; break; }
            actualK = i + 1;
        }

        byte[] palette = new byte[actualK * 3];
        for (int i = 0; i < actualK; i++)
        {
            long weight = Vol(ref cube[i], _vwt);
            if (weight > 0)
            {
                palette[i * 3 + 0] = (byte)(Vol(ref cube[i], _vmr) / weight);
                palette[i * 3 + 1] = (byte)(Vol(ref cube[i], _vmg) / weight);
                palette[i * 3 + 2] = (byte)(Vol(ref cube[i], _vmb) / weight);
            }
        }

        byte[] mappingLut = BuildMappingLut(palette);

        byte[] indices;
        var pxSpan = new ReadOnlySpan<byte>(pixels, pixelLength);
        if (enableDithering)
        {
            indices = ApplyDitheringWithLut(pxSpan, width, height, palette, mappingLut);
        }
        else
        {
            indices = ApplyMappingOnly(pixels, pixelLength, width, height, mappingLut);
        }
        return (palette, indices);
    }

    private unsafe void BuildHistogram(byte* pixels, int pixelLength)
    {
        // 小图：单线程直接累加进主直方图，省掉每线程的租借/清零与全量合并。
        if (pixelLength / 3 < HistogramParallelPixelThreshold)
        {
            Array.Clear(_vwt, 0, HistogramVolume);
            Array.Clear(_vmr, 0, HistogramVolume);
            Array.Clear(_vmg, 0, HistogramVolume);
            Array.Clear(_vmb, 0, HistogramVolume);
            Array.Clear(_m2, 0, HistogramVolume);

            int len = pixelLength / 3;
            for (int i = 0; i < len; i++)
            {
                int baseIdx = i * 3;
                int r = pixels[baseIdx];
                int g = pixels[baseIdx + 1];
                int b = pixels[baseIdx + 2];
                int idx = (((r >> 3) + 1) * SIZE * SIZE) + (((g >> 3) + 1) * SIZE) + ((b >> 3) + 1);
                _vwt[idx]++;
                _vmr[idx] += r;
                _vmg[idx] += g;
                _vmb[idx] += b;
                _m2[idx] += (double)r * r + (double)g * g + (double)b * b;
            }
            return;
        }

        BuildHistogramParallel(pixels, pixelLength);
    }

    private unsafe void BuildHistogramParallel(byte* pixels, int pixelLength)
    {
        Array.Clear(_vwt, 0, _vwt.Length);
        Array.Clear(_vmr, 0, _vmr.Length);
        Array.Clear(_vmg, 0, _vmg.Length);
        Array.Clear(_vmb, 0, _vmb.Length);
        Array.Clear(_m2, 0, _m2.Length);

        int threadCount = Math.Min(Environment.ProcessorCount, Math.Max(1, pixelLength / 3));
        int len = pixelLength / 3;
        int blockSize = len / threadCount;

        Parallel.For(0, threadCount, t =>
        {
            long[] tVwt = ArrayPool<long>.Shared.Rent(HistogramVolume);
            long[] tVmr = ArrayPool<long>.Shared.Rent(HistogramVolume);
            long[] tVmg = ArrayPool<long>.Shared.Rent(HistogramVolume);
            long[] tVmb = ArrayPool<long>.Shared.Rent(HistogramVolume);
            double[] tM2 = ArrayPool<double>.Shared.Rent(HistogramVolume);

            try
            {
                Array.Clear(tVwt, 0, HistogramVolume);
                Array.Clear(tVmr, 0, HistogramVolume);
                Array.Clear(tVmg, 0, HistogramVolume);
                Array.Clear(tVmb, 0, HistogramVolume);
                Array.Clear(tM2, 0, HistogramVolume);

                int start = t * blockSize;
                int end = (t == threadCount - 1) ? len : (t + 1) * blockSize;

                for (int i = start; i < end; i++)
                {
                    int baseIdx = i * 3;
                    int r = (pixels[baseIdx] >> 3) + 1;
                    int g = (pixels[baseIdx + 1] >> 3) + 1;
                    int b = (pixels[baseIdx + 2] >> 3) + 1;
                    int idx = (r * SIZE * SIZE) + (g * SIZE) + b;
                    tVwt[idx]++;
                    tVmr[idx] += pixels[baseIdx];
                    tVmg[idx] += pixels[baseIdx + 1];
                    tVmb[idx] += pixels[baseIdx + 2];
                    tM2[idx] += (double)pixels[baseIdx] * pixels[baseIdx] + (double)pixels[baseIdx + 1] * pixels[baseIdx + 1] + (double)pixels[baseIdx + 2] * pixels[baseIdx + 2];
                }

                lock (_vwt)
                {
                    for (int i = 0; i < HistogramVolume; i++)
                    {
                        _vwt[i] += tVwt[i];
                        _vmr[i] += tVmr[i];
                        _vmg[i] += tVmg[i];
                        _vmb[i] += tVmb[i];
                        _m2[i] += tM2[i];
                    }
                }
            }
            finally
            {
                ArrayPool<long>.Shared.Return(tVwt);
                ArrayPool<long>.Shared.Return(tVmr);
                ArrayPool<long>.Shared.Return(tVmg);
                ArrayPool<long>.Shared.Return(tVmb);
                ArrayPool<double>.Shared.Return(tM2);
            }
        });
    }

    private void CalculateMoments()
    {
        for (int r = 1; r < SIZE; r++)
        {
            Span<long> areaWt = stackalloc long[SIZE];
            Span<long> areaMr = stackalloc long[SIZE];
            Span<long> areaMg = stackalloc long[SIZE];
            Span<long> areaMb = stackalloc long[SIZE];
            Span<double> areaM2 = stackalloc double[SIZE];
            for (int g = 1; g < SIZE; g++)
            {
                long lineWt = 0, lineMr = 0, lineMg = 0, lineMb = 0;
                double lineM2 = 0;
                for (int b = 1; b < SIZE; b++)
                {
                    int idx = (r * SIZE * SIZE) + (g * SIZE) + b;
                    lineWt += _vwt[idx]; lineMr += _vmr[idx]; lineMg += _vmg[idx]; lineMb += _vmb[idx]; lineM2 += _m2[idx];
                    areaWt[b] += lineWt; areaMr[b] += lineMr; areaMg[b] += lineMg; areaMb[b] += lineMb; areaM2[b] += lineM2;
                    int prevR = ((r - 1) * SIZE * SIZE) + (g * SIZE) + b;
                    _vwt[idx] = _vwt[prevR] + areaWt[b]; _vmr[idx] = _vmr[prevR] + areaMr[b]; _vmg[idx] = _vmg[prevR] + areaMg[b]; _vmb[idx] = _vmb[prevR] + areaMb[b]; _m2[idx] = _m2[prevR] + areaM2[b];
                }
            }
        }
    }

    private static long Vol(ref Box cube, long[] m)
    {
        return m[(cube.r1 * SIZE * SIZE) + (cube.g1 * SIZE) + cube.b1] - m[(cube.r0 * SIZE * SIZE) + (cube.g1 * SIZE) + cube.b1] - m[(cube.r1 * SIZE * SIZE) + (cube.g0 * SIZE) + cube.b1] + m[(cube.r0 * SIZE * SIZE) + (cube.g0 * SIZE) + cube.b1] - m[(cube.r1 * SIZE * SIZE) + (cube.g1 * SIZE) + cube.b0] + m[(cube.r0 * SIZE * SIZE) + (cube.g1 * SIZE) + cube.b0] + m[(cube.r1 * SIZE * SIZE) + (cube.g0 * SIZE) + cube.b0] - m[(cube.r0 * SIZE * SIZE) + (cube.g0 * SIZE) + cube.b0];
    }

    private static long Top(ref Box cube, int dir, int pos, long[] m)
    {
        switch (dir)
        {
            case 0: return m[(pos * SIZE * SIZE) + (cube.g1 * SIZE) + cube.b1] - m[(pos * SIZE * SIZE) + (cube.g0 * SIZE) + cube.b1] - m[(pos * SIZE * SIZE) + (cube.g1 * SIZE) + cube.b0] + m[(pos * SIZE * SIZE) + (cube.g0 * SIZE) + cube.b0];
            case 1: return m[(cube.r1 * SIZE * SIZE) + (pos * SIZE) + cube.b1] - m[(cube.r0 * SIZE * SIZE) + (pos * SIZE) + cube.b1] - m[(cube.r1 * SIZE * SIZE) + (pos * SIZE) + cube.b0] + m[(cube.r0 * SIZE * SIZE) + (pos * SIZE) + cube.b0];
            case 2: return m[(cube.r1 * SIZE * SIZE) + (cube.g1 * SIZE) + pos] - m[(cube.r0 * SIZE * SIZE) + (cube.g1 * SIZE) + pos] - m[(cube.r1 * SIZE * SIZE) + (cube.g0 * SIZE) + pos] + m[(cube.r0 * SIZE * SIZE) + (cube.g0 * SIZE) + pos];
            default: return 0;
        }
    }

    private double Variance(ref Box cube)
    {
        double dr = Vol(ref cube, _vmr), dg = Vol(ref cube, _vmg), db = Vol(ref cube, _vmb), wt = Vol(ref cube, _vwt);
        if (wt <= 0) return 0;
        return Vol2(ref cube, _m2) - (dr * dr + dg * dg + db * db) / wt;
    }

    private static double Vol2(ref Box cube, double[] m)
    {
        return m[(cube.r1 * SIZE * SIZE) + (cube.g1 * SIZE) + cube.b1] - m[(cube.r0 * SIZE * SIZE) + (cube.g1 * SIZE) + cube.b1] - m[(cube.r1 * SIZE * SIZE) + (cube.g0 * SIZE) + cube.b1] + m[(cube.r0 * SIZE * SIZE) + (cube.g0 * SIZE) + cube.b1] - m[(cube.r1 * SIZE * SIZE) + (cube.g1 * SIZE) + cube.b0] + m[(cube.r0 * SIZE * SIZE) + (cube.g1 * SIZE) + cube.b0] + m[(cube.r1 * SIZE * SIZE) + (cube.g0 * SIZE) + cube.b0] - m[(cube.r0 * SIZE * SIZE) + (cube.g0 * SIZE) + cube.b0];
    }

    private bool Split(ref Box b1, ref Box b2)
    {
        double maxVariance = 0; int bestDir = -1, bestPos = -1;
        for (int dir = 0; dir < 3; dir++)
        {
            int start = dir == 0 ? b1.r0 + 1 : (dir == 1 ? b1.g0 + 1 : b1.b0 + 1);
            int end = dir == 0 ? b1.r1 : (dir == 1 ? b1.g1 : b1.b1);
            long totalWt = Vol(ref b1, _vwt), totalMr = Vol(ref b1, _vmr), totalMg = Vol(ref b1, _vmg), totalMb = Vol(ref b1, _vmb);
            long currentWt = 0, currentMr = 0, currentMg = 0, currentMb = 0;
            for (int pos = start; pos < end; pos++)
            {
                currentWt += Top(ref b1, dir, pos, _vwt); currentMr += Top(ref b1, dir, pos, _vmr); currentMg += Top(ref b1, dir, pos, _vmg); currentMb += Top(ref b1, dir, pos, _vmb);
                if (currentWt == 0 || currentWt == totalWt) continue;
                double var = (double)(currentMr * currentMr + currentMg * currentMg + currentMb * currentMb) / currentWt + (double)((totalMr - currentMr) * (totalMr - currentMr) + (totalMg - currentMg) * (totalMg - currentMg) + (totalMb - currentMb) * (totalMb - currentMb)) / (totalWt - currentWt);
                if (var > maxVariance) { maxVariance = var; bestDir = dir; bestPos = pos; }
            }
        }
        if (bestDir == -1) return false;
        b2 = b1;
        if (bestDir == 0) b1.r1 = b2.r0 = bestPos; else if (bestDir == 1) b1.g1 = b2.g0 = bestPos; else b1.b1 = b2.b0 = bestPos;
        b1.vol = (b1.r1 - b1.r0) * (b1.g1 - b1.g0) * (b1.b1 - b1.b0);
        b2.vol = (b2.r1 - b2.r0) * (b2.g1 - b2.g0) * (b2.b1 - b2.b0);
        return true;
    }

    private byte[] BuildMappingLut(byte[] palette)
    {
        int paletteCount = palette.Length / 3;
        byte[] lut = new byte[HistogramVolume];
        Parallel.For(0, SIZE, r =>
        {
            float fr = (r == 0) ? 0 : (r - 0.5f) * 8;
            for (int g = 0; g < SIZE; g++)
            {
                float fg = (g == 0) ? 0 : (g - 0.5f) * 8;
                for (int b = 0; b < SIZE; b++)
                {
                    float fb = (b == 0) ? 0 : (b - 0.5f) * 8;
                    int bestIndex = 0; float minSqDist = float.MaxValue;
                    for (int i = 0; i < paletteCount; i++)
                    {
                        float dr = fr - palette[i * 3], dg = fg - palette[i * 3 + 1], db = fb - palette[i * 3 + 2];
                        float dist = dr * dr + dg * dg + db * db;
                        if (dist < minSqDist) { minSqDist = dist; bestIndex = i; if (dist == 0) break; }
                    }
                    lut[(r * SIZE * SIZE) + (g * SIZE) + b] = (byte)bestIndex;
                }
            }
        });
        return lut;
    }

    private byte[] ApplyDitheringWithLut(ReadOnlySpan<byte> pixels, int width, int height, byte[] palette, byte[] lut)
    {
        byte[] indices = new byte[width * height];
        int errorBufferLength = (width + 2) * 3;
        float[] rowErrorIn = ArrayPool<float>.Shared.Rent(errorBufferLength);
        float[] rowErrorOut = ArrayPool<float>.Shared.Rent(errorBufferLength);
        try
        {
            Array.Clear(rowErrorIn, 0, errorBufferLength);

            // 误差扩散改写为滚动寄存器形式，去掉每像素 12 次内存读改写：
            //   - 同行左邻扩散（原 currentRowError[x+1] 上的 7/16 项）用寄存器携带，
            //     读取时再叠加到上一行留在该槽位的误差上；
            //   - 下一行三个槽位（x / x+1 / x+2）的累加用三个滚动寄存器，
            //     第 x 槽在像素 x 处理完集齐 1/16、5/16、3/16 三份贡献后一次性写出。
            // 加法的操作数与先后顺序与逐像素版一致，浮点结果逐位相同。
            for (int y = 0; y < height; y++)
            {
                int rowOffset = y * width * 3;
                int indexOffset = y * width;

                float carryR = 0, carryG = 0, carryB = 0;
                float next0R = 0, next0G = 0, next0B = 0;
                float next1R = 0, next1G = 0, next1B = 0;
                float next2R = 0, next2G = 0, next2B = 0;

                for (int x = 0; x < width; x++)
                {
                    int pxOff = rowOffset + x * 3;
                    // 槽位 x+1 上仍是上一行扩散过来的误差，本行左邻的 7/16 叠加在其上
                    int inOff = (x + 1) * 3;
                    float leftR = rowErrorIn[inOff] + carryR;
                    float leftG = rowErrorIn[inOff + 1] + carryG;
                    float leftB = rowErrorIn[inOff + 2] + carryB;
                    float r = Math.Clamp(pixels[pxOff] + leftR, 0, 255);
                    float g = Math.Clamp(pixels[pxOff + 1] + leftG, 0, 255);
                    float b = Math.Clamp(pixels[pxOff + 2] + leftB, 0, 255);
                    int bestIndex = lut[(((int)r >> 3) + 1) * SIZE * SIZE + (((int)g >> 3) + 1) * SIZE + (((int)b >> 3) + 1)];
                    indices[indexOffset + x] = (byte)bestIndex;
                    int palOff = bestIndex * 3;
                    float er = (r - palette[palOff]) * InvSixteen;
                    float eg = (g - palette[palOff + 1]) * InvSixteen;
                    float eb = (b - palette[palOff + 2]) * InvSixteen;

                    int outOff = x * 3;
                    rowErrorOut[outOff] = next0R + er * 3;
                    rowErrorOut[outOff + 1] = next0G + eg * 3;
                    rowErrorOut[outOff + 2] = next0B + eb * 3;

                    carryR = er * 7;
                    carryG = eg * 7;
                    carryB = eb * 7;
                    next0R = next1R + er * 5;
                    next0G = next1G + eg * 5;
                    next0B = next1B + eb * 5;
                    next1R = next2R + er;
                    next1G = next2G + eg;
                    next1B = next2B + eb;
                    next2R = 0;
                    next2G = 0;
                    next2B = 0;
                }

                // 末两槽（width / width+1）不再收到 3/16 与 5/16 项
                int tailOff = width * 3;
                rowErrorOut[tailOff] = next0R;
                rowErrorOut[tailOff + 1] = next0G;
                rowErrorOut[tailOff + 2] = next0B;
                rowErrorOut[tailOff + 3] = next1R;
                rowErrorOut[tailOff + 4] = next1G;
                rowErrorOut[tailOff + 5] = next1B;

                (rowErrorIn, rowErrorOut) = (rowErrorOut, rowErrorIn);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rowErrorIn);
            ArrayPool<float>.Shared.Return(rowErrorOut);
        }
        return indices;
    }

    private unsafe byte[] ApplyMappingOnly(byte* pixels, int pixelLength, int width, int height, byte[] lut)
    {
        byte[] indices = new byte[width * height];
        Parallel.For(0, height, y =>
        {
            int rowPixels = y * width, rowSrc = rowPixels * 3;
            for (int x = 0; x < width; x++)
            {
                int s = rowSrc + x * 3;
                int r = (pixels[s] >> 3) + 1, g = (pixels[s + 1] >> 3) + 1, b = (pixels[s + 2] >> 3) + 1;
                indices[rowPixels + x] = lut[(r * SIZE * SIZE) + (g * SIZE) + b];
            }
        });
        return indices;
    }

    /// <summary>
    /// 执行 Dispose 操作。
    /// </summary>
    public void Dispose()
    {
        ArrayPool<long>.Shared.Return(_vwt);
        ArrayPool<long>.Shared.Return(_vmr);
        ArrayPool<long>.Shared.Return(_vmg);
        ArrayPool<long>.Shared.Return(_vmb);
        ArrayPool<double>.Shared.Return(_m2);
    }
}
