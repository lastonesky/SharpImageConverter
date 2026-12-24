namespace SharpImageConverter.Formats.Webp;

/// <summary>
/// RGBA → YUV 4:2:0（BT.601 有限范围）转换。
///
/// 亮度采用 libwebp <c>src/dsp/yuv.h</c> 的 16 位定点系数（<c>YUV_FIX = 16</c>）：
/// <c>Y = (16839·R + 33059·G + 6420·B + 32768 + 16·2^16) &gt;&gt; 16</c>，
/// 色度 <c>U/V</c> 同样为其固定点系数，偏置 128。
///
/// 色度下采样采用 2×2 子块平均，但按 libwebp 默认路径（<c>USE_GAMMA_COMPRESSION</c>
/// 编译期无条件开启）先逐像素把 gamma 编码的 RGB 解码到线性光域求和，再编码回 gamma，
/// 最后一次性转成 U/V。线性域平均能补偿色度子采样的分辨率损失，抑制高对比边缘偏色。
/// 非偶宽高的最后一列/行通过边缘复制参与平均（与 libwebp 的 SUM2 / stride=0 末行等价）。
/// </summary>
internal static class Vp8Yuv
{
    private const int YuvFix = 16;
    private const int YuvHalf = 1 << (YuvFix - 1);

    // libwebp src/dsp/yuv.h 的 BT.601 固定点系数（Y / U / V），逐值对齐。
    private const int YR = 16839;
    private const int YG = 33059;
    private const int YB = 6420;
    private const int UR = -9719;
    private const int UG = -19081;
    private const int UB = 28800;
    private const int VR = 28800;
    private const int VG = -24116;
    private const int VB = -4684;

    // libwebp dsp/yuv.c 的 gamma 校正表（USE_GAMMA_COMPRESSION 默认开启）：
    // GammaToLinear: 8bit gamma → 12bit 线性光；LinearToGamma: 线性 → 4× 的 gamma 值。
    private const int GammaFix = 12;
    private const int GammaTabFix = 7;
    private const int GammaTabSize = 1 << (GammaFix - GammaTabFix); // 32
    private const double KGamma = 0.80;
    private const int GammaScale = (1 << GammaFix) - 1;       // 4095
    private const int GammaTabScale = 1 << GammaTabFix;        // 128
    private const int GammaTabRounder = (1 << GammaTabFix) >> 1; // 64

    // libwebp yuv.c 的逆 alpha 乘法表（USE_INVERSE_ALPHA_TABLE）：
    // (sum * kInvAlpha[a]) >> (AlphaFix - 2) 近似 4*sum/a。
    private const int AlphaFix = 19;
    private const int AlphaSumMax = 4 * 255;

    private static readonly ushort[] KGammaToLinearTab = new ushort[256];
    private static readonly int[] KLinearToGammaTab = new int[GammaTabSize + 1];
    private static readonly int[] KInvAlpha = new int[AlphaSumMax + 1];

    static Vp8Yuv()
    {
        // 与 WebPInitGammaTables 逐式一致：+0.5 后截断（round-half-up）。
        double scale = (double)(1 << GammaTabFix) / GammaScale;
        double norm = 1.0 / 255.0;
        for (int v = 0; v <= 255; v++)
            KGammaToLinearTab[v] = (ushort)(Math.Pow(norm * v, KGamma) * GammaScale + 0.5);
        for (int v = 0; v <= GammaTabSize; v++)
            KLinearToGammaTab[v] = (int)(255.0 * Math.Pow(scale * v, 1.0 / KGamma) + 0.5);

        uint numerator = ((1u << (AlphaFix - 2)) - 1) << 2;
        for (int a = 1; a <= AlphaSumMax; a++)
            KInvAlpha[a] = (int)(numerator / (uint)a);
    }

    private static int GammaToLinear(int v) => KGammaToLinearTab[v];

    /// <summary>线性值插值回 4× gamma 值（Interpolate + (y+64)&gt;&gt;7）。</summary>
    private static int LinearToGamma(int baseValue, int shift)
    {
        int v = baseValue << shift;
        int tabPos = v >> (GammaTabFix + 2);              // 整数部分（>>9）
        int x = v & ((GammaTabScale << 2) - 1);           // 小数部分（&511）
        int v0 = KLinearToGammaTab[tabPos];
        int v1 = KLinearToGammaTab[tabPos + 1];
        int y = v1 * x + v0 * ((GammaTabScale << 2) - x); // 注意 x 配 v1
        return (y + GammaTabRounder) >> GammaTabFix;
    }

    /// <summary>色度平面行距（半宽）。</summary>
    internal static int ChromaWidth(int width) => (width + 1) / 2;

    /// <summary>色度平面高度（半高）。</summary>
    internal static int ChromaHeight(int height) => (height + 1) / 2;

    /// <summary>
    /// 把 RGBA 转成 Y / U / V 平面。
    /// </summary>
    /// <param name="rgba">RGBA 像素，长度必须为 width·height·4。</param>
    /// <param name="width">图像宽度。</param>
    /// <param name="height">图像高度。</param>
    /// <param name="y">亮度平面，长度 width·height（行距 = width）。</param>
    /// <param name="u">U 平面，长度 ChromaWidth·ChromaHeight（行距 = ChromaWidth）。</param>
    /// <param name="v">V 平面，同上。</param>
    /// <param name="fancy">true 时改用 4×4 权重 (1,3,3,1)⊗(1,3,3,1)/64 的锐化下采样，仅用于对拍。</param>
    internal static void ToYuv420(ReadOnlySpan<byte> rgba, int width, int height,
        byte[] y, byte[] u, byte[] v, bool fancy = false)
    {
        for (int row = 0; row < height; row++)
        {
            int src = row * width * 4;
            int dst = row * width;
            for (int col = 0; col < width; col++, src += 4, dst++)
            {
                int r = rgba[src];
                int g = rgba[src + 1];
                int b = rgba[src + 2];
                y[dst] = (byte)((YR * r + YG * g + YB * b + YuvHalf + (16 << YuvFix)) >> YuvFix);
            }
        }

        int cw = ChromaWidth(width);
        int chh = ChromaHeight(height);
        for (int cy = 0; cy < chh; cy++)
        {
            for (int cx = 0; cx < cw; cx++)
            {
                long sumR = 0, sumG = 0, sumB = 0;
                int weight = 0;
                if (!fancy)
                {
                    int x0 = cx * 2;
                    int x1 = Math.Min(x0 + 1, width - 1);
                    int y0 = cy * 2;
                    int y1 = Math.Min(y0 + 1, height - 1);
                    int i00 = (y0 * width + x0) * 4;
                    int i10 = (y0 * width + x1) * 4;
                    int i01 = (y1 * width + x0) * 4;
                    int i11 = (y1 * width + x1) * 4;
                    int alphaSum = rgba[i00 + 3] + rgba[i10 + 3] + rgba[i01 + 3] + rgba[i11 + 3];
                    if (alphaSum == 0 || alphaSum == AlphaSumMax)
                    {
                        // SUM4：4 个采样点先各自 gamma→linear，线性域求和，再一次性 linear→gamma。
                        // 边缘复制的点会被重复求和，与 libwebp 奇宽 SUM2(shift=1)/末行 stride=0 等价。
                        long linR = GammaToLinear(rgba[i00])
                                  + GammaToLinear(rgba[i10])
                                  + GammaToLinear(rgba[i01])
                                  + GammaToLinear(rgba[i11]);
                        long linG = GammaToLinear(rgba[i00 + 1])
                                  + GammaToLinear(rgba[i10 + 1])
                                  + GammaToLinear(rgba[i01 + 1])
                                  + GammaToLinear(rgba[i11 + 1]);
                        long linB = GammaToLinear(rgba[i00 + 2])
                                  + GammaToLinear(rgba[i10 + 2])
                                  + GammaToLinear(rgba[i01 + 2])
                                  + GammaToLinear(rgba[i11 + 2]);
                        sumR = LinearToGamma((int)linR, 0);
                        sumG = LinearToGamma((int)linG, 0);
                        sumB = LinearToGamma((int)linB, 0);
                    }
                    else
                    {
                        // WebPAccumulateRGBA 的 alpha 加权路径：透明/半透明像素按 alpha 加权
                        // 参与线性光平均，避免全透明像素的 RGB 向色度渗色。
                        sumR = WeightedGamma(rgba, i00, i10, i01, i11, 0, alphaSum);
                        sumG = WeightedGamma(rgba, i00, i10, i01, i11, 1, alphaSum);
                        sumB = WeightedGamma(rgba, i00, i10, i01, i11, 2, alphaSum);
                    }
                    weight = 4;
                }
                else
                {
                    for (int dy = 0; dy < 4; dy++)
                    {
                        int sy = Math.Min(Math.Max(cy * 2 - 1 + dy, 0), height - 1);
                        int wy = FancyWeights[dy];
                        for (int dx = 0; dx < 4; dx++)
                        {
                            int sx = Math.Min(Math.Max(cx * 2 - 1 + dx, 0), width - 1);
                            Accumulate(rgba, width, sx, sy, FancyWeights[dx] * wy, ref sumR, ref sumG, ref sumB);
                        }
                    }
                    weight = 64;
                }

                long uValue = UR * sumR + UG * sumG + UB * sumB;
                long vValue = VR * sumR + VG * sumG + VB * sumB;
                // 偏置与舍入项按总权重放大，随后一次右移还原为平均值。
                long offset = (long)(128 << YuvFix) * weight;
                long round = (long)YuvHalf * weight;
                int idx = cy * cw + cx;
                // libwebp VP8ClipUV：色度钳位到 [0,255]，避免极端 RGB 下 byte 回绕。
                long uRaw = (uValue + round + offset) / (weight << YuvFix);
                long vRaw = (vValue + round + offset) / (weight << YuvFix);
                u[idx] = (byte)(uRaw < 0 ? 0 : uRaw > 255 ? 255 : uRaw);
                v[idx] = (byte)(vRaw < 0 ? 0 : vRaw > 255 ? 255 : vRaw);
            }
        }
    }

    /// <summary>
    /// alpha 加权的线性光平均（libwebp LinearToGammaWeighted + DIVIDE_BY_ALPHA）：
    /// sum = Σ a_i·linear(p_i)，结果按 4× 归一化后线性→gamma。
    /// </summary>
    private static int WeightedGamma(ReadOnlySpan<byte> rgba,
        int i00, int i10, int i01, int i11, int channel, int alphaSum)
    {
        long sum = (long)rgba[i00 + 3] * GammaToLinear(rgba[i00 + channel])
                 + (long)rgba[i10 + 3] * GammaToLinear(rgba[i10 + channel])
                 + (long)rgba[i01 + 3] * GammaToLinear(rgba[i01 + channel])
                 + (long)rgba[i11 + 3] * GammaToLinear(rgba[i11 + channel]);
        int avg = (int)((sum * KInvAlpha[alphaSum]) >> (AlphaFix - 2));
        return LinearToGamma(avg, 0);
    }

    private static readonly int[] FancyWeights = { 1, 3, 3, 1 };

    private static void Accumulate(ReadOnlySpan<byte> rgba, int width, int x, int y, int weight,
        ref long sumR, ref long sumG, ref long sumB)
    {
        int off = (y * width + x) * 4;
        sumR += (long)rgba[off] * weight;
        sumG += (long)rgba[off + 1] * weight;
        sumB += (long)rgba[off + 2] * weight;
    }
}
