namespace SharpImageConverter.Formats.Webp;

/// <summary>
/// VP8 有损关键帧（intra-only）解码结果：三个 YUV420 平面，按紧凑行距存放（无 padding）。
/// </summary>
internal sealed class Vp8DecodedImage
{
    internal Vp8DecodedImage(int width, int height, byte[] y, byte[] u, byte[] v)
    {
        Width = width;
        Height = height;
        Y = y;
        U = u;
        V = v;
    }

    internal int Width { get; }

    internal int Height { get; }

    /// <summary>亮度平面，行距即 <see cref="Width"/>。</summary>
    internal byte[] Y { get; }

    /// <summary>色度 U 平面，行距即 <see cref="StrideUV"/>。</summary>
    internal byte[] U { get; }

    /// <summary>色度 V 平面，行距即 <see cref="StrideUV"/>。</summary>
    internal byte[] V { get; }

    internal int StrideY => Width;

    internal int StrideUV => (Width + 1) / 2;
}

/// <summary>
/// VP8 关键帧解码器（RFC 6386 / libwebp src/dec 的托管移植）。
///
/// 覆盖范围：
/// <list type="bullet">
/// <item>帧标签、关键帧图像头（start code / 宽高 / scale）、颜色空间与裁剪标志；</item>
/// <item>分段头、环内滤波头、量化头、token 概率更新头与 skip 概率；</item>
/// <item>1..8 个 token 分区（按宏块行 <c>mb_y &amp; num_parts_minus_one</c> 选择）；</item>
/// <item>宏块层：segment / skip / i4x4 判定、16×16 与 4×4 帧内模式、色度模式；</item>
/// <item>残差 token 解码（含分类码表）、反量化、逆 WHT + 4×4 逆 DCT 重建；</item>
/// <item>simple / complex 环内滤波；</item>
/// <item>输出 YUV420 平面（彩色转换由上层的 <see cref="Vp8YuvToRgb"/> 完成）。</item>
/// </list>
///
/// 内存布局说明：解码需要同时保存"未滤波重建（供帧内预测读取）"与"滤波后输出"两套平面，
/// 因为 VP8 规定帧内预测必须使用未滤波的相邻像素（libwebp 用 yuv_b 缓存 + cache_y 输出平面实现）。
/// 这里改为持久化全平面：
/// <list type="bullet">
/// <item>重建平面四周留 <see cref="Pad"/> 像素 padding，左边界填 129、上空行填 127，与 libwebp 的
/// 边界初始化语义一致；这样可省略 libwebp 每宏块的左列 4 像素搬运（Copy32b）与顶行缓存（yuv_t）；</item>
/// <item>输出平面无 padding，只覆盖完整的宏块网格，最终按真实宽高裁剪。</item>
/// </list>
///
/// 实例持有整帧私有状态，不可跨线程共享；静态 <c>Decode</c> 每次调用创建独立实例，线程安全。
/// </summary>
internal sealed class Vp8Decoder
{
    /// <summary>重建平面的四周 padding（左 1 列、上 1 行是预测边界所需，右 4 列供 4×4 右上样本复制）。</summary>
    private const int Pad = 8;

    /// <summary>
    /// 4×4 子块在宏块内的扫描顺序（对应 libwebp frame_dec.c 的 kScan）。C 版本按固定的
    /// 暂存区行距 BPS=32 展开，本实现的平面行距随宏块数变化，因此在分配平面时按实际
    /// 行距生成该表。
    /// </summary>
    private int[] _kScan = Array.Empty<int>();

    private readonly byte[] _data;

    private int _offset;
    private int _width;
    private int _height;
    private int _mbW;
    private int _mbH;

    private Vp8BoolDecoder _partition0 = null!;
    private Vp8BoolDecoder[] _parts = Array.Empty<Vp8BoolDecoder>();
    private int _numPartsMinusOne;

    // ---- 分段头（RFC 6386 §9.3）----
    private bool _useSegment;
    private bool _updateMap;
    private bool _absoluteDelta;
    private readonly int[] _segQuantizer = new int[4];
    private readonly int[] _segFilterStrength = new int[4];
    private readonly byte[] _segProbs = { 255, 255, 255 };

    // ---- 滤波头（RFC 6386 §9.4）----
    private bool _filterSimple;
    private bool _useLfDelta;
    private int _filterLevel;
    private int _sharpness;
    private readonly int[] _refLfDelta = new int[4];
    private readonly int[] _modeLfDelta = new int[4];
    private int _filterType; // 0=不滤波, 1=simple, 2=complex

    // ---- 量化矩阵（RFC 6386 §9.6 / §14.1）----
    private readonly int[] _y1Dc = new int[4];
    private readonly int[] _y1Ac = new int[4];
    private readonly int[] _y2Dc = new int[4];
    private readonly int[] _y2Ac = new int[4];
    private readonly int[] _uvDc = new int[4];
    private readonly int[] _uvAc = new int[4];
    /// <summary>每段色度 AC 的原始量化索引（q + dq_uv_ac，未 expand），供抖动幅度查表。</summary>
    private readonly int[] _uvQuant = new int[4];

    // ---- token 概率与 skip 概率（RFC 6386 §13.3）----
    // 扁平表：[(type * 8 + band) * 3 + ctx] * 11 + p，与 CoeffsProba0 的四维结构等价。
    private readonly byte[] _proba = new byte[4 * 8 * 3 * 11];
    private bool _useSkipProba;
    private int _skipProb;

    // ---- 逐宏块（按行复用）----
    private int[] _mbNz = Array.Empty<int>();
    private int[] _mbNzDc = Array.Empty<int>();
    private int _leftNz;
    private int _leftNzDc;
    private byte[] _topModes = Array.Empty<byte>();
    private readonly byte[] _leftModes = new byte[4];

    private byte[] _segmentOfMb = Array.Empty<byte>();
    private byte[] _skipOfMb = Array.Empty<byte>();
    private bool[] _isI4X4OfMb = Array.Empty<bool>();
    private byte[] _imodes = Array.Empty<byte>();
    private byte[] _uvModeOfMb = Array.Empty<byte>();
    private uint[] _nonZeroY = Array.Empty<uint>();
    private uint[] _nonZeroUv = Array.Empty<uint>();
    private bool[] _fInnerOfMb = Array.Empty<bool>();
    private readonly short[] _coeffs = new short[384];
    private readonly short[] _dcTmp = new short[16];

    // ---- 预计算的滤波强度 [segment][i4x4]----
    private readonly int[,] _fLimit = new int[4, 2];
    private readonly int[,] _fILevel = new int[4, 2];
    private readonly int[,] _fHev = new int[4, 2];
    private readonly bool[,] _fInner = new bool[4, 2];

    // ---- 平面（重建 / 输出）----
    private byte[] _reconY = Array.Empty<byte>();
    private byte[] _reconU = Array.Empty<byte>();
    private byte[] _reconV = Array.Empty<byte>();
    private int _strideReconY;
    private int _strideReconUv;

    private byte[] _outY = Array.Empty<byte>();
    private byte[] _outU = Array.Empty<byte>();
    private byte[] _outV = Array.Empty<byte>();
    private int _strideOutY;
    private int _strideOutUv;

    // ---- 行级流式（窗口化）模式 ----
    // 整帧模式：平面覆盖完整宏块网格，基址随 mbY 推进（与原有行为完全一致）。
    // 窗口模式：重建平面只保留 "上方边界行 + 当前 16/8 行"，输出平面只保留 "上一宏块行 + 当前宏块行"，
    // 每完成一行宏块后把当前半区平移到上一半区。基址固定，由 Vp8RowDecoder 逐行驱动。
    private readonly bool _windowed;
    private int _curReconYBase;
    private int _curReconUvBase;
    private int _curOutYBase;
    private int _curOutUvBase;
    private int _nextMbY;

    // ---- 色度抖动（可选，默认关闭）----
    // 对照 libwebp utils/random_utils.c 与 dsp/dec.c 的 VP8DitherCombine8x8_C。
    // ditheringStrength 为 0 时不启用，输出与 libwebp 默认解码逐位一致。
    private readonly int _ditheringStrength;
    private readonly uint[] _ditherTab = new uint[55];
    private int _ditherIndex1;
    private int _ditherIndex2;
    private readonly int[] _segDither = new int[4];
    private bool _ditherEnabled;
    private int[] _mbDither = Array.Empty<int>();

    private const int WindowReconRowsY = 17;
    private const int WindowReconRowsUv = 9;
    private const int WindowOutRowsY = 32;
    private const int WindowOutRowsUv = 16;

    private Vp8Decoder(byte[] data, bool windowed, int ditheringStrength = 0)
    {
        _data = data;
        _windowed = windowed;
        _ditheringStrength = Math.Clamp(ditheringStrength, 0, 100);
    }

    /// <summary>帧标签的最低有效位为 0 表示关键帧（RFC 6386 §9.1）。</summary>
    public static bool IsKeyFrame(ReadOnlySpan<byte> chunk) =>
        chunk.Length >= 3 && (chunk[0] & 1) == 0;

    /// <summary>
    /// 解码一个完整的 VP8 关键帧 chunk（不含 RIFF 容器包装）。
    /// 非关键帧、不可显示帧等不受支持的形态抛 <see cref="WebpUnsupportedException"/>；
    /// 截断或损坏的位流抛 <see cref="WebpBitstreamException"/>。
    /// </summary>
    public static Vp8DecodedImage Decode(ReadOnlySpan<byte> chunk)
        => Decode(chunk, 0);

    /// <summary>
    /// 解码 VP8 关键帧，并对低量化色度块叠加抖动以抑制色带。
    /// <paramref name="ditheringStrength"/> 取 0..100，对应 libwebp 的
    /// <c>WebPDecoderOptions.dithering_strength</c>；0 表示关闭。
    /// </summary>
    public static Vp8DecodedImage Decode(ReadOnlySpan<byte> chunk, int ditheringStrength)
    {
        var decoder = new Vp8Decoder(chunk.ToArray(), windowed: false, ditheringStrength);
        return decoder.Run();
    }

    /// <summary>
    /// 创建窗口化解码器：平面只保留行级流式解码所需的窗口，由调用方逐宏块行推进。
    /// 与静态 <c>Decode</c> 共用全部头解析 / 宏块解码 / 滤波逻辑，输出逐字节一致。
    /// </summary>
    internal static Vp8Decoder CreateWindowed(byte[] data) => new(data, windowed: true);

    private Vp8DecodedImage Run()
    {
        ParseFrameHeader();
        // 整帧解码的像素上限只约束整帧路径（窗口/逐行模式的内存与像素总数无关）。
        if (!_windowed)
            WebpDecoder.ValidatePixelCount(_width, _height);
        ParseGlobalHeader();
        AllocatePlanes();
        DecodeFrame();
        return CropOutput();
    }

    // ==================================================================
    //  行级流式驱动（窗口模式）
    // ==================================================================

    /// <summary>
    /// 窗口模式初始化：解析帧头 / 全局头、分配窗口平面并预计算滤波强度。
    /// 必须在读取任何宏块行之前调用一次。
    /// </summary>
    internal void BeginRowStream()
    {
        ParseFrameHeader();
        ParseGlobalHeader();
        AllocatePlanes();
        PrecomputeFilterStrengths();
        InitDithering();
        _nextMbY = 0;
        _curReconYBase = _strideReconY;
        _curReconUvBase = _strideReconUv;
        _curOutYBase = 16 * _strideOutY;
        _curOutUvBase = 8 * _strideOutUv;
    }

    /// <summary>是否还有未解码的宏块行。</summary>
    internal bool HasMoreMacroblockRows => _nextMbY < _mbH;

    /// <summary>最近一次解码完成（已重建并滤波）的宏块行号；尚未解码任何行时为 -1。</summary>
    internal int CurrentMacroblockRow => _nextMbY - 1;

    /// <summary>
    /// 解码、重建并滤波下一宏块行。返回后不会自动平移窗口，
    /// 以便调用方在 "上一半区 / 当前半区" 都仍有效时交付该行产生的输出。
    /// </summary>
    internal void DecodeNextMacroblockRow()
    {
        if (!_windowed)
            throw new InvalidOperationException("整帧解码器不支持逐宏块行驱动");
        if (_nextMbY >= _mbH)
            throw new InvalidOperationException("所有宏块行均已解码");

        DecodeMacroblockRow(_nextMbY);
        _nextMbY++;
    }

    /// <summary>
    /// 把当前半区平移到上一半区（重建平面最后一行 / 输出平面当前 16、8 行）。
    /// 调用方必须已交付所有依赖当前半区的输出行。
    /// </summary>
    internal void SlideWindows()
    {
        if (!_windowed)
            throw new InvalidOperationException("整帧解码器不支持窗口平移");

        Array.Copy(_reconY, 16 * _strideReconY, _reconY, 0, _strideReconY);
        Array.Copy(_reconU, 8 * _strideReconUv, _reconU, 0, _strideReconUv);
        Array.Copy(_reconV, 8 * _strideReconUv, _reconV, 0, _strideReconUv);
        Array.Copy(_outY, 16 * _strideOutY, _outY, 0, 16 * _strideOutY);
        Array.Copy(_outU, 8 * _strideOutUv, _outU, 0, 8 * _strideOutUv);
        Array.Copy(_outV, 8 * _strideOutUv, _outV, 0, 8 * _strideOutUv);
    }

    internal int Width => _width;
    internal int Height => _height;
    internal byte[] OutY => _outY;
    internal byte[] OutU => _outU;
    internal byte[] OutV => _outV;
    internal int StrideOutY => _strideOutY;
    internal int StrideOutUv => _strideOutUv;

    // ==================================================================
    //  帧头（RFC 6386 §9.1 / §9.2）
    // ==================================================================

    private void ParseFrameHeader()
    {
        if (_data.Length < 4)
            throw new WebpBitstreamException("VP8 帧数据过短，无法读取帧标签");

        uint bits = (uint)(_data[0] | (_data[1] << 8) | (_data[2] << 16));
        if ((bits & 1u) != 0)
        {
            // RFC 9649 §2.1：WebP 的有损压缩使用 VP8 帧内（intra-frame）编码，ANMF 帧数据
            // 必须是 VP8 关键帧。非关键帧不属于 WebP 的合法输入，libwebp 同样以
            // VP8_STATUS_UNSUPPORTED_FEATURE（"Not a key frame."）显式拒绝，故这里是规范要求的
            // 拒绝路径，而不是待实现的功能——任何实现都不可能把它解出来。
            throw new WebpUnsupportedException(
                "VP8 非关键帧（inter frame）不属于 WebP：RFC 9649 规定有损 WebP 仅使用 VP8 帧内编码、" +
                "ANMF 帧数据必须为 VP8 关键帧（libwebp 亦拒绝此类输入）");
        }

        int profile = (int)((bits >> 1) & 7u);
        if (profile > 3)
            throw new WebpBitstreamException($"VP8 profile {profile} 超出规范范围");

        if (((bits >> 4) & 1u) == 0)
            throw new WebpUnsupportedException("VP8 关键帧被标记为不显示（show_frame=0）");

        int partitionLength = (int)(bits >> 5);
        _offset = 3;

        if (_data.Length - _offset < 7)
            throw new WebpBitstreamException("VP8 关键帧图像头截断");
        if (_data[_offset] != 0x9D || _data[_offset + 1] != 0x01 || _data[_offset + 2] != 0x2A)
            throw new WebpBitstreamException("VP8 起始码 0x9D012A 校验失败");

        // 宽高各 14 位；高 2 位是显示比例（scale），不参与解码。
        _width = ((_data[_offset + 4] << 8) | _data[_offset + 3]) & 0x3FFF;
        _height = ((_data[_offset + 6] << 8) | _data[_offset + 5]) & 0x3FFF;
        _offset += 7;

        if (_width == 0 || _height == 0)
            throw new WebpBitstreamException("VP8 图像宽高为 0");

        if (partitionLength > _data.Length - _offset)
            throw new WebpBitstreamException("VP8 partition0 长度超出 chunk 数据范围");

        _mbW = (_width + 15) >> 4;
        _mbH = (_height + 15) >> 4;

        _partition0 = new Vp8BoolDecoder(_data, _offset, partitionLength);
        if (!_partition0.IsValid)
            throw new WebpBitstreamException("VP8 partition0 首字节为 0xFF，违反 value < range");
        _offset += partitionLength;
    }

    // ==================================================================
    //  全局头（§9.3 - §9.9、§13.3）
    // ==================================================================

    private void ParseGlobalHeader()
    {
        // 关键帧颜色空间 / 裁剪类型标志：解码流程不使用，仅消费掉。
        _partition0.GetBit(128);
        _partition0.GetBit(128);

        ParseSegmentHeader();
        ParseFilterHeader();
        ParsePartitions();
        ParseQuant();

        // §9.7 的 update_proba 标志：本实现每次都用完整概率表，故忽略其值。
        _partition0.GetBit(128);
        ParseProba();
    }

    private void ParseSegmentHeader()
    {
        _useSegment = _partition0.GetBit(128) != 0;
        if (_useSegment)
        {
            _updateMap = _partition0.GetBit(128) != 0;
            if (_partition0.GetBit(128) != 0)
            {
                _absoluteDelta = _partition0.GetBit(128) != 0;
                for (int s = 0; s < 4; s++)
                    _segQuantizer[s] = _partition0.GetBit(128) != 0 ? _partition0.GetSignedValue(7) : 0;
                for (int s = 0; s < 4; s++)
                    _segFilterStrength[s] = _partition0.GetBit(128) != 0 ? _partition0.GetSignedValue(6) : 0;
            }
            if (_updateMap)
            {
                for (int s = 0; s < 3; s++)
                    _segProbs[s] = _partition0.GetBit(128) != 0 ? (byte)_partition0.GetValue(8) : (byte)255;
            }
        }
        else
        {
            _updateMap = false;
        }

        if (_partition0.Eof)
            throw new WebpBitstreamException("VP8 分段头截断");
    }

    private void ParseFilterHeader()
    {
        _filterSimple = _partition0.GetBit(128) != 0;
        _filterLevel = (int)_partition0.GetValue(6);
        _sharpness = (int)_partition0.GetValue(3);
        _useLfDelta = _partition0.GetBit(128) != 0;
        if (_useLfDelta && _partition0.GetBit(128) != 0)
        {
            for (int i = 0; i < 4; i++)
            {
                if (_partition0.GetBit(128) != 0)
                    _refLfDelta[i] = _partition0.GetSignedValue(6);
            }
            for (int i = 0; i < 4; i++)
            {
                if (_partition0.GetBit(128) != 0)
                    _modeLfDelta[i] = _partition0.GetSignedValue(6);
            }
        }

        _filterType = _filterLevel == 0 ? 0 : _filterSimple ? 1 : 2;

        if (_partition0.Eof)
            throw new WebpBitstreamException("VP8 滤波头截断");
    }

    private void ParsePartitions()
    {
        _numPartsMinusOne = (1 << (int)_partition0.GetValue(2)) - 1;

        int remaining = _data.Length - _offset;
        if (remaining < 3 * _numPartsMinusOne)
            throw new WebpBitstreamException("VP8 token 分区大小表截断");

        _parts = new Vp8BoolDecoder[_numPartsMinusOne + 1];
        int szPos = _offset;
        int partStart = _offset + 3 * _numPartsMinusOne;
        int sizeLeft = remaining - 3 * _numPartsMinusOne;

        for (int p = 0; p < _numPartsMinusOne; p++)
        {
            int psize = _data[szPos] | (_data[szPos + 1] << 8) | (_data[szPos + 2] << 16);
            if (psize > sizeLeft)
                psize = sizeLeft;
            _parts[p] = new Vp8BoolDecoder(_data, partStart, psize);
            if (!_parts[p].IsValid)
                throw new WebpBitstreamException($"VP8 token 分区 {p} 首字节为 0xFF");
            partStart += psize;
            sizeLeft -= psize;
            szPos += 3;
        }

        if (partStart >= _data.Length)
            throw new WebpBitstreamException("VP8 最后一个 token 分区没有数据");

        _parts[_numPartsMinusOne] = new Vp8BoolDecoder(_data, partStart, sizeLeft);
        if (!_parts[_numPartsMinusOne].IsValid)
            throw new WebpBitstreamException("VP8 最后一个 token 分区首字节为 0xFF");
    }

    private static int Clip(int v, int max) => v < 0 ? 0 : (v > max ? max : v);

    private void ParseQuant()
    {
        int baseQ = (int)_partition0.GetValue(7);
        int dqY1Dc = _partition0.GetBit(128) != 0 ? _partition0.GetSignedValue(4) : 0;
        int dqY2Dc = _partition0.GetBit(128) != 0 ? _partition0.GetSignedValue(4) : 0;
        int dqY2Ac = _partition0.GetBit(128) != 0 ? _partition0.GetSignedValue(4) : 0;
        int dqUvDc = _partition0.GetBit(128) != 0 ? _partition0.GetSignedValue(4) : 0;
        int dqUvAc = _partition0.GetBit(128) != 0 ? _partition0.GetSignedValue(4) : 0;

        for (int i = 0; i < 4; i++)
        {
            int q;
            if (_useSegment)
            {
                q = _segQuantizer[i];
                if (!_absoluteDelta)
                    q += baseQ;
            }
            else
            {
                if (i > 0)
                {
                    _y1Dc[i] = _y1Dc[0];
                    _y1Ac[i] = _y1Ac[0];
                    _y2Dc[i] = _y2Dc[0];
                    _y2Ac[i] = _y2Ac[0];
                    _uvDc[i] = _uvDc[0];
                    _uvAc[i] = _uvAc[0];
                    _uvQuant[i] = _uvQuant[0];
                    continue;
                }
                q = baseQ;
            }

            _y1Dc[i] = Vp8Tables.DcQuantTable[Clip(q + dqY1Dc, 127)];
            _y1Ac[i] = Vp8Tables.AcQuantTable[Clip(q, 127)];

            _y2Dc[i] = Vp8Tables.DcQuantTable[Clip(q + dqY2Dc, 127)] * 2;
            // C 注释：对 x ∈ [0,284]，x*155/100 与 (x*101581)>>16 逐位等价。
            _y2Ac[i] = (Vp8Tables.AcQuantTable[Clip(q + dqY2Ac, 127)] * 101581) >> 16;
            if (_y2Ac[i] < 8)
                _y2Ac[i] = 8;

            _uvDc[i] = Vp8Tables.DcQuantTable[Clip(q + dqUvDc, 117)];
            _uvAc[i] = Vp8Tables.AcQuantTable[Clip(q + dqUvAc, 127)];
            _uvQuant[i] = q + dqUvAc;
        }
    }

    private void ParseProba()
    {
        var dflt = Vp8Tables.CoeffsProba0;
        var update = Vp8Tables.CoeffsUpdateProba;
        for (int t = 0; t < 4; t++)
        {
            for (int b = 0; b < 8; b++)
            {
                for (int c = 0; c < 3; c++)
                {
                    for (int p = 0; p < 11; p++)
                    {
                        byte v = _partition0.GetBit(update[t, b, c, p]) != 0
                            ? (byte)_partition0.GetValue(8)
                            : dflt[t, b, c, p];
                        _proba[((t * 8 + b) * 3 + c) * 11 + p] = v;
                    }
                }
            }
        }

        _useSkipProba = _partition0.GetBit(128) != 0;
        _skipProb = _useSkipProba ? (int)_partition0.GetValue(8) : 0;
    }

    // ==================================================================
    //  平面分配与初始化
    // ==================================================================

    private void AllocatePlanes()
    {
        _strideReconY = Pad * 2 + _mbW * 16;
        _strideReconUv = Pad * 2 + _mbW * 8;
        _strideOutY = _mbW * 16;
        _strideOutUv = _mbW * 8;

        if (_windowed)
        {
            // 窗口模式：重建平面 = 1 行上边界 + 当前 16/8 行；输出平面 = 上一宏块行 + 当前宏块行。
            // 上边界行沿用 127，左边界列沿用 129；每行宏块完成后由 SlideWindows 把当前内容
            // 平移到窗口前半区，因此基址在整个流式解码期间保持固定。
            _reconY = new byte[_strideReconY * WindowReconRowsY];
            _reconU = new byte[_strideReconUv * WindowReconRowsUv];
            _reconV = new byte[_strideReconUv * WindowReconRowsUv];
            _outY = new byte[_strideOutY * WindowOutRowsY];
            _outU = new byte[_strideOutUv * WindowOutRowsUv];
            _outV = new byte[_strideOutUv * WindowOutRowsUv];

            // 第 0 行是 "图像上边界"：libwebp 在该行始终为 127，用于首个宏块行的预测。
            Array.Fill(_reconY, (byte)127, 0, _strideReconY);
            Array.Fill(_reconU, (byte)127, 0, _strideReconUv);
            Array.Fill(_reconV, (byte)127, 0, _strideReconUv);

            // 左边界 129 只用于当前行；第 0 行保持 127 以匹配整帧模式的上边界语义。
            for (int row = 1; row < WindowReconRowsY; row++)
                _reconY[row * _strideReconY + Pad - 1] = 129;
            for (int row = 1; row < WindowReconRowsUv; row++)
            {
                _reconU[row * _strideReconUv + Pad - 1] = 129;
                _reconV[row * _strideReconUv + Pad - 1] = 129;
            }
        }
        else
        {
            int hReconY = Pad * 2 + _mbH * 16;
            _reconY = new byte[_strideReconY * hReconY];

            int hReconUv = Pad * 2 + _mbH * 8;
            _reconU = new byte[_strideReconUv * hReconUv];
            _reconV = new byte[_strideReconUv * hReconUv];

            // 图像上边界：libwebp 用 127（RFC 6386 约定"不可用样本"）。整个上空行统一填 127 即可，
            // 因为只在首个宏块行被读取，且 libwebp 在该行也始终为 127。
            for (int row = 0; row < Pad; row++)
            {
                int rowStart = row * _strideReconY;
                Array.Fill(_reconY, (byte)127, rowStart, _strideReconY);
            }
            for (int row = 0; row < Pad; row++)
            {
                int rowStart = row * _strideReconUv;
                Array.Fill(_reconU, (byte)127, rowStart, _strideReconUv);
                Array.Fill(_reconV, (byte)127, rowStart, _strideReconUv);
            }

            // 图像左边界：libwebp 用 129。只对第 0 个宏块列的左邻样本可见。
            for (int row = Pad; row < hReconY; row++)
                _reconY[row * _strideReconY + Pad - 1] = 129;
            for (int row = Pad; row < hReconUv; row++)
            {
                _reconU[row * _strideReconUv + Pad - 1] = 129;
                _reconV[row * _strideReconUv + Pad - 1] = 129;
            }

            _outY = new byte[_strideOutY * (_mbH * 16)];
            _outU = new byte[_strideOutUv * (_mbH * 8)];
            _outV = new byte[_strideOutUv * (_mbH * 8)];
        }

        // 4×4 子块偏移按重建平面实际行距展开（对应 frame_dec.c 的 kScan，但那里行距固定为 BPS=32）。
        _kScan = new int[16];
        for (int n = 0; n < 16; n++)
            _kScan[n] = (n & 3) * 4 + (n >> 2) * 4 * _strideReconY;

        _mbNz = new int[_mbW];
        _mbNzDc = new int[_mbW];
        _topModes = new byte[_mbW * 4];
        _segmentOfMb = new byte[_mbW];
        _skipOfMb = new byte[_mbW];
        _isI4X4OfMb = new bool[_mbW];
        _imodes = new byte[_mbW * 16];
        _uvModeOfMb = new byte[_mbW];
        _nonZeroY = new uint[_mbW];
        _nonZeroUv = new uint[_mbW];
        _mbDither = new int[_mbW];
        _fInnerOfMb = new bool[_mbW];
    }

    /// <summary>
    /// 预计算每个 segment × i4x4/i16x16 组合的滤波强度（frame_dec.c PrecomputeFilterStrengths）。
    /// </summary>
    private void PrecomputeFilterStrengths()
    {
        for (int s = 0; s < 4; s++)
        {
            int baseLevel;
            if (_useSegment)
            {
                baseLevel = _segFilterStrength[s];
                if (!_absoluteDelta)
                    baseLevel += _filterLevel;
            }
            else
            {
                baseLevel = _filterLevel;
            }

            for (int i4x4 = 0; i4x4 <= 1; i4x4++)
            {
                int level = baseLevel;
                if (_useLfDelta)
                {
                    level += _refLfDelta[0];
                    if (i4x4 != 0)
                        level += _modeLfDelta[0];
                }
                level = Math.Clamp(level, 0, 63);

                _fInner[s, i4x4] = i4x4 != 0;
                if (level > 0)
                {
                    int ilevel = level;
                    if (_sharpness > 0)
                    {
                        ilevel >>= _sharpness > 4 ? 2 : 1;
                        if (ilevel > 9 - _sharpness)
                            ilevel = 9 - _sharpness;
                    }
                    if (ilevel < 1)
                        ilevel = 1;
                    _fILevel[s, i4x4] = ilevel;
                    _fLimit[s, i4x4] = 2 * level + ilevel;
                    _fHev[s, i4x4] = level >= 40 ? 2 : (level >= 15 ? 1 : 0);
                }
                else
                {
                    _fLimit[s, i4x4] = 0;
                }
            }
        }
    }

    // ==================================================================
    //  色度抖动（可选，默认关闭；对照 libwebp frame_dec.c / random_utils.c）
    // ==================================================================

    // utils/random_utils.c: VP8RandomBits2 的 Knuth 差分随机表。
    private static readonly uint[] DitherRandomTable =
    {
        0x0de15230, 0x03b31886, 0x775faccb, 0x1c88626a, 0x68385c55, 0x14b3b828,
        0x4a85fef8, 0x49ddb84b, 0x64fcf397, 0x5c550289, 0x4a290000, 0x0d7ec1da,
        0x5940b7ab, 0x5492577d, 0x4e19ca72, 0x38d38c69, 0x0c01ee65, 0x32a1755f,
        0x5437f652, 0x5abb2c32, 0x0faa57b1, 0x73f533e7, 0x685feeda, 0x7563cce2,
        0x6e990e83, 0x4730a7ed, 0x4fc0d9c6, 0x496b153c, 0x4f1403fa, 0x541afb0c,
        0x73990b32, 0x26d7cb1c, 0x6fcc3706, 0x2cbb77d8, 0x75762f2a, 0x6425ccdd,
        0x24b35461, 0x0a7d8715, 0x220414a8, 0x141ebf67, 0x56b41583, 0x73e502e3,
        0x44cab16f, 0x28264d42, 0x73baaefb, 0x0a50ebed, 0x1d6ab6fb, 0x0d3ad40b,
        0x35db3b68, 0x2b081e83, 0x77ce6b95, 0x5181e5f0, 0x78853bbc, 0x009f9494,
        0x27e5ed3c,
    };

    // frame_dec.c: kQuantToDitherAmp[DITHER_AMP_TAB_SIZE=12]
    private static readonly int[] QuantToDitherAmp = { 8, 7, 6, 4, 4, 2, 2, 2, 1, 1, 1, 1 };
    private const int DitherAmpTabSize = 12;
    private const int MinDitherAmp = 4;
    private const int DitherRandomFix = 8;        // VP8_RANDOM_DITHER_FIX
    private const int DitherAmpBits = 7;          // VP8_DITHER_AMP_BITS
    private const int DitherAmpCenter = 1 << DitherAmpBits;
    private const int DitherDescale = 4;          // VP8_DITHER_DESCALE
    private const int DitherDescaleRounder = 1 << (DitherDescale - 1);

    /// <summary>按抖动力度与每段色度量化步长初始化抖动状态（在滤波强度之后调用）。</summary>
    private void InitDithering()
    {
        if (_ditheringStrength <= 0)
            return;

        // frame_dec.c VP8InitDithering: f = strength * max_amp / 100
        int maxAmp = (1 << DitherRandomFix) - 1;
        int f = _ditheringStrength * maxAmp / 100;
        if (f <= 0)
            return;

        int allAmp = 0;
        for (int s = 0; s < 4; s++)
        {
            // frame_dec.c VP8InitDithering 使用 dqm->uv_quant：原始量化索引（q + dq_uv_ac），
            // 不是反量化步长 _uvAc；仅 < DITHER_AMP_TAB_SIZE(12) 时按表取幅度。
            int uvQuant = _uvQuant[s];
            if (uvQuant < DitherAmpTabSize)
            {
                int idx = uvQuant < 0 ? 0 : uvQuant;
                _segDither[s] = (f * QuantToDitherAmp[idx]) >> 3;
            }
            allAmp |= _segDither[s];
        }
        if (allAmp == 0)
            return;

        Array.Copy(DitherRandomTable, _ditherTab, DitherRandomTable.Length);
        _ditherIndex1 = 0;
        _ditherIndex2 = 31;
        // VP8InitRandom(..., 1.0f) 使 amp = 1<<DITHER_RANDOM_FIX；DitherRow 直接传该值。
        _ditherEnabled = true;
        if (_mbDither.Length != _mbW)
            _mbDither = new int[_mbW];
    }

    /// <summary>VP8RandomBits2(rg, DITHER_AMP_BITS+1, amp)。</summary>
    private int NextDitherRandom(int numBits, int amp)
    {
        unchecked
        {
            // 与 C 的 uint32 差分严格同构：负数补 (1u<<31) 后按位模式续算。
            int diff = (int)(_ditherTab[_ditherIndex1] - _ditherTab[_ditherIndex2]);
            if (diff < 0) diff += 1 << 31;
            _ditherTab[_ditherIndex1] = (uint)diff;
            if (++_ditherIndex1 == DitherRandomTable.Length) _ditherIndex1 = 0;
            if (++_ditherIndex2 == DitherRandomTable.Length) _ditherIndex2 = 0;

            diff = (int)((uint)diff << 1) >> (32 - numBits);
            diff = (diff * amp) >> DitherRandomFix;
            diff += 1 << (numBits - 1);
            return diff;
        }
    }

    /// <summary>对刚滤波完的宏块行的 U/V 平面应用抖动（frame_dec.c DitherRow）。</summary>
    private void DitherRow(int mbY)
    {
        int uvBase = _curOutUvBase;
        for (int mbX = 0; mbX < _mbW; mbX++)
        {
            // 每宏块抖动幅度已在残差解析时确定：显式 skip 帧为 0，
            // 色度有 AC 系数（non_zero_uv & 0xaa）时为 0（frame_dec.c ParseResiduals / VP8DecodeMB）。
            int amp = _mbDither[mbX];
            if (amp < MinDitherAmp)
                continue;

            int offUv = uvBase + mbX * 8;
            Dither8x8(_outU, offUv, _strideOutUv, amp);
            Dither8x8(_outV, offUv, _strideOutUv, amp);
        }
    }

    /// <summary>Dither8x8 + VP8DitherCombine8x8_C：生成 8×8 抖动噪声并叠加到色度块。</summary>
    private void Dither8x8(byte[] dst, int offset, int stride, int amp)
    {
        Span<byte> dither = stackalloc byte[64];
        for (int i = 0; i < 64; i++)
            dither[i] = (byte)NextDitherRandom(DitherAmpBits + 1, amp);

        for (int j = 0; j < 8; j++)
        {
            for (int i = 0; i < 8; i++)
            {
                int delta0 = dither[i] - DitherAmpCenter;
                int delta1 = (delta0 + DitherDescaleRounder) >> DitherDescale;
                int v = dst[offset + j * stride + i] + delta1;
                dst[offset + j * stride + i] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
            }
        }
    }

    // ==================================================================
    //  帧级解码循环
    // ==================================================================

    private void DecodeFrame()
    {
        PrecomputeFilterStrengths();
        InitDithering();
        _nextMbY = 0;

        while (_nextMbY < _mbH)
        {
            // 整帧模式与行级模式共用同一套基址语义：基址指向当前宏块行在平面中的起点。
            _curReconYBase = (Pad + _nextMbY * 16) * _strideReconY;
            _curReconUvBase = (Pad + _nextMbY * 8) * _strideReconUv;
            _curOutYBase = _nextMbY * 16 * _strideOutY;
            _curOutUvBase = _nextMbY * 8 * _strideOutUv;

            DecodeMacroblockRow(_nextMbY);
            _nextMbY++;
        }
    }

    /// <summary>解码一个宏块行：intra 模式、全部宏块、输出拷贝与环内滤波。</summary>
    private void DecodeMacroblockRow(int mbY)
    {
        Vp8BoolDecoder tokenBr = _parts[mbY & _numPartsMinusOne];

        ParseIntraModeRow(mbY);
        if (_partition0.Eof)
            throw new WebpBitstreamException("VP8 partition0 提前结束（intra 模式行截断）");

        for (int mbX = 0; mbX < _mbW; mbX++)
        {
            DecodeMacroblock(tokenBr, mbX, mbY);
            if (tokenBr.Eof)
                throw new WebpBitstreamException(
                    $"VP8 token 分区提前结束（宏块 {mbX},{mbY}）");
        }

        // 对应 VP8InitScanline：清空左侧上下文。
        _leftNz = 0;
        _leftNzDc = 0;
        Array.Clear(_leftModes);

        CopyRowToOutput(mbY);
        FilterRow(mbY);
        if (_ditherEnabled) DitherRow(mbY);
    }

    private void ParseIntraModeRow(int mbY)
    {
        for (int mbX = 0; mbX < _mbW; mbX++)
            ParseIntraMode(mbX);
    }

    /// <summary>
    /// 解析单个宏块的头信息（tree_dec.c ParseIntraMode）：segment、skip、i4x4 判定与帧内模式。
    /// </summary>
    private void ParseIntraMode(int mbX)
    {
        int segment = 0;
        if (_updateMap)
        {
            segment = _partition0.GetBit(_segProbs[0]) == 0
                ? _partition0.GetBit(_segProbs[1])
                : _partition0.GetBit(_segProbs[2]) + 2;
        }
        _segmentOfMb[mbX] = (byte)segment;

        if (_useSkipProba)
            _skipOfMb[mbX] = (byte)_partition0.GetBit(_skipProb);

        bool isI4X4 = _partition0.GetBit(145) == 0;
        _isI4X4OfMb[mbX] = isI4X4;
        int modesBase = mbX * 16;

        if (!isI4X4)
        {
            // 16×16 亮度模式的硬编码树（12.2）：DC / V / H / TM。
            int ymode = _partition0.GetBit(156) != 0
                ? (_partition0.GetBit(128) != 0 ? 1 : 3)
                : (_partition0.GetBit(163) != 0 ? 2 : 0);
            _imodes[modesBase] = (byte)ymode;
            Array.Fill(_topModes, (byte)ymode, mbX * 4, 4);
            Array.Fill(_leftModes, (byte)ymode);
        }
        else
        {
            int topBase = mbX * 4;
            for (int y = 0; y < 4; y++)
            {
                int ymode = _leftModes[y];
                for (int x = 0; x < 4; x++)
                {
                    ymode = Vp8ModeTree.Read(_partition0, _topModes[topBase + x], ymode);
                    _topModes[topBase + x] = (byte)ymode;
                    _imodes[modesBase + y * 4 + x] = (byte)ymode;
                }
                _leftModes[y] = (byte)ymode;
            }
        }

        // 色度模式硬编码树（12.2）：DC / V / H / TM。
        _uvModeOfMb[mbX] = (byte)(_partition0.GetBit(142) == 0
            ? 0
            : _partition0.GetBit(114) == 0
                ? 2
                : (_partition0.GetBit(183) != 0 ? 1 : 3));
    }

    // ==================================================================
    //  残差解码（§13.2 / §13.3）
    // ==================================================================

    private static uint NzCodeBits(uint nzCoeffs, int nz, bool dcNonZero)
    {
        nzCoeffs <<= 2;
        nzCoeffs |= nz > 3 ? 3u : (nz > 1 ? 2u : (dcNonZero ? 1u : 0u));
        return nzCoeffs;
    }

    private int GetLargeValue(Vp8BoolDecoder br, ReadOnlySpan<byte> p)
    {
        if (br.GetBit(p[3]) == 0)
        {
            if (br.GetBit(p[4]) == 0)
                return 2;
            return 3 + br.GetBit(p[5]);
        }

        if (br.GetBit(p[6]) == 0)
        {
            if (br.GetBit(p[7]) == 0)
                return 5 + br.GetBit(159);
            int v = 7 + 2 * br.GetBit(165);
            return v + br.GetBit(145);
        }

        int bit1 = br.GetBit(p[8]);
        int bit0 = br.GetBit(p[9 + bit1]);
        int cat = 2 * bit1 + bit0;
        ReadOnlySpan<byte> tab = cat switch
        {
            0 => Vp8Tables.Cat3Probs,
            1 => Vp8Tables.Cat4Probs,
            2 => Vp8Tables.Cat5Probs,
            _ => Vp8Tables.Cat6Probs,
        };
        int value = 0;
        foreach (byte prob in tab)
            value += value + br.GetBit(prob);
        return value + 3 + (8 << cat);
    }

    /// <summary>
    /// 解码单个 4×4 块的系数（vp8_dec.c GetCoeffsFast）。返回"最后一个非零系数位置 + 1"。
    /// </summary>
    /// <param name="type">0=i16x16 的 AC，1=Y2 的 DC，2=色度，3=i4x4</param>
    /// <param name="ctx">非零上下文（0..2）</param>
    /// <param name="first">起始扫描位置（i16x16 为 1，其余为 0）</param>
    private int GetCoeffs(Vp8BoolDecoder br, int type, int ctx, int dqDc, int dqAc, int first, Span<short> dstCoeffs)
    {
        ReadOnlySpan<byte> bands = Vp8Tables.Bands;
        int n = first;
        ReadOnlySpan<byte> p = ProbCell(type, bands[n], ctx);

        for (; n < 16; ++n)
        {
            if (br.GetBit(p[0]) == 0)
                return n; // 上一个系数就是最后一个非零系数

            while (br.GetBit(p[1]) == 0)
            {
                ++n;
                if (n == 16)
                    return 16;
                p = ProbCell(type, bands[n], 0);
            }

            int v;
            if (br.GetBit(p[2]) == 0)
            {
                v = 1;
                p = ProbCell(type, bands[n + 1], 1);
            }
            else
            {
                v = GetLargeValue(br, p);
                p = ProbCell(type, bands[n + 1], 2);
            }

            int signedValue = br.GetSigned(v);
            int dq = n > 0 ? dqAc : dqDc;
            dstCoeffs[Vp8Tables.Zigzag[n]] = unchecked((short)(signedValue * dq));
        }
        return 16;
    }

    private ReadOnlySpan<byte> ProbCell(int type, byte band, int ctx) =>
        _proba.AsSpan(((type * 8 + band) * 3 + ctx) * 11, 11);

    /// <summary>
    /// 解析一个宏块的全部残差（vp8_dec.c ParseResiduals），返回 C 语义的 skip 标志
    /// （1 表示整块无非零系数）。
    /// </summary>
    private int ParseResiduals(Vp8BoolDecoder br, int mbX, int segment, bool isI4X4)
    {
        short[] coeffs = _coeffs;
        Array.Clear(coeffs, 0, coeffs.Length);

        int first;
        int acType;
        if (!isI4X4)
        {
            // Y2 块的 16 个 DC 系数（§13.2）。
            Span<short> dc = _dcTmp;
            dc.Clear();
            int ctx = _mbNzDc[mbX] + _leftNzDc;
            int nz = GetCoeffs(br, 1, ctx, _y2Dc[segment], _y2Ac[segment], 0, dc);
            _mbNzDc[mbX] = _leftNzDc = nz > 0 ? 1 : 0;

            if (nz > 1)
            {
                Vp8Idct.TransformWHT(dc, coeffs);
            }
            else
            {
                // 只有 DC：内联简化变换。
                int dc0 = (dc[0] + 3) >> 3;
                for (int i = 0; i < 16 * 16; i += 16)
                    coeffs[i] = (short)dc0;
            }
            first = 1;
            acType = 0;
        }
        else
        {
            first = 0;
            acType = 3;
        }

        int tnz = _mbNz[mbX] & 0x0f;
        int lnz = _leftNz & 0x0f;
        uint nonZeroY = 0;
        int block = 0;

        for (int y = 0; y < 4; y++)
        {
            int l = lnz & 1;
            uint nzCoeffs = 0;
            for (int x = 0; x < 4; x++)
            {
                int ctx = l + (tnz & 1);
                int nz = GetCoeffs(br, acType, ctx, _y1Dc[segment], _y1Ac[segment], first,
                                  coeffs.AsSpan(block * 16, 16));
                l = nz > first ? 1 : 0;
                tnz = (tnz >> 1) | (l << 7);
                nzCoeffs = NzCodeBits(nzCoeffs, nz, coeffs[block * 16] != 0);
                block++;
            }
            tnz >>= 4;
            lnz = (lnz >> 1) | (l << 7);
            nonZeroY = (nonZeroY << 8) | nzCoeffs;
        }

        int outTopNz = tnz;
        int outLeftNz = lnz >> 4;

        uint nonZeroUv = 0;
        block = 16;
        for (int ch = 0; ch < 4; ch += 2)
        {
            uint nzCoeffs = 0;
            tnz = _mbNz[mbX] >> (4 + ch);
            lnz = _leftNz >> (4 + ch);
            for (int y = 0; y < 2; y++)
            {
                int l = lnz & 1;
                for (int x = 0; x < 2; x++)
                {
                    int ctx = l + (tnz & 1);
                    int nz = GetCoeffs(br, 2, ctx, _uvDc[segment], _uvAc[segment], 0,
                                      coeffs.AsSpan(block * 16, 16));
                    l = nz > 0 ? 1 : 0;
                    tnz = (tnz >> 1) | (l << 3);
                    nzCoeffs = NzCodeBits(nzCoeffs, nz, coeffs[block * 16] != 0);
                    block++;
                }
                tnz >>= 2;
                lnz = (lnz >> 1) | (l << 5);
            }
            nonZeroUv |= nzCoeffs << (4 * ch);
            outTopNz |= (tnz << 4) << ch;
            outLeftNz |= (lnz & 0xf0) << ch;
        }

        _mbNz[mbX] = outTopNz;
        _leftNz = outLeftNz;
        _nonZeroY[mbX] = nonZeroY;
        _nonZeroUv[mbX] = nonZeroUv;

        return (nonZeroY | nonZeroUv) == 0 ? 1 : 0;
    }

    // ==================================================================
    //  宏块解码与重建
    // ==================================================================

    private void DecodeMacroblock(Vp8BoolDecoder tokenBr, int mbX, int mbY)
    {
        bool isI4X4 = _isI4X4OfMb[mbX];
        int segment = _segmentOfMb[mbX];
        bool explicitSkip = _useSkipProba && _skipOfMb[mbX] != 0;
        int skipped;

        if (explicitSkip)
        {
            _leftNz = _mbNz[mbX] = 0;
            if (!isI4X4)
                _leftNzDc = _mbNzDc[mbX] = 0;
            _nonZeroY[mbX] = 0;
            _nonZeroUv[mbX] = 0;
            // 显式 skip 宏块不抖动（libwebp VP8DecodeMB: block->dither = 0）。
            _mbDither[mbX] = 0;
            skipped = 1;
        }
        else
        {
            skipped = ParseResiduals(tokenBr, mbX, segment, isI4X4);
            // libwebp ParseResiduals: block->dither = (non_zero_uv & 0xaaaa) ? 0 : q->dither。
            _mbDither[mbX] = (_nonZeroUv[mbX] & 0xaaaa) == 0 ? _segDither[segment] : 0;
        }

        // f_inner = i4x4 || 本宏块存在非零系数
        _fInnerOfMb[mbX] = isI4X4 || skipped == 0;

        ReconstructMacroblock(mbX, mbY);
    }

    private static int CheckMode(int mbX, int mbY, int mode)
    {
        if (mode == 0) // B_DC_PRED
        {
            if (mbX == 0)
                return mbY == 0 ? 6 : 5; // NOTOPLEFT / NOLEFT
            return mbY == 0 ? 4 : 0;     // NOTOP / 正常 DC
        }
        return mode;
    }

    /// <summary>
    /// 重建一个宏块（frame_dec.c ReconstructRow 中单个宏块的部分）。
    /// 在持久化的 recon 平面上做帧内预测 + 逆变换；预测读取的相邻像素始终是未滤波的重建值。
    /// </summary>
    private void ReconstructMacroblock(int mbX, int mbY)
    {
        int strideY = _strideReconY;
        int yOff = _curReconYBase + Pad + mbX * 16;
        short[] coeffs = _coeffs;
        uint bits = _nonZeroY[mbX];

        if (_isI4X4OfMb[mbX])
        {
            PrepareTopRight(mbX, mbY, yOff);
            for (int n = 0; n < 16; n++, bits <<= 2)
            {
                int off = yOff + _kScan[n];
                Vp8IntraPred.Pred4(_imodes[mbX * 16 + n], _reconY, off, strideY);
                DoTransform(bits, coeffs, n * 16, _reconY, off, strideY);
            }
        }
        else
        {
            int pred = CheckMode(mbX, mbY, _imodes[mbX * 16]);
            int mode = pred >= 4 ? 0 : pred;
            bool hasTop = pred != 4 && pred != 6;
            bool hasLeft = pred != 5 && pred != 6;
            Vp8IntraPred.Pred16(mode, hasTop, hasLeft, _reconY, yOff, strideY);
            if (bits != 0)
            {
                for (int n = 0; n < 16; n++, bits <<= 2)
                    DoTransform(bits, coeffs, n * 16, _reconY, yOff + _kScan[n], strideY);
            }
        }

        int strideUv = _strideReconUv;
        int uvOff = _curReconUvBase + Pad + mbX * 8;
        int uvPred = CheckMode(mbX, mbY, _uvModeOfMb[mbX]);
        int uvMode = uvPred >= 4 ? 0 : uvPred;
        bool uvHasTop = uvPred != 4 && uvPred != 6;
        bool uvHasLeft = uvPred != 5 && uvPred != 6;
        Vp8IntraPred.Pred8(uvMode, uvHasTop, uvHasLeft, _reconU, uvOff, strideUv);
        Vp8IntraPred.Pred8(uvMode, uvHasTop, uvHasLeft, _reconV, uvOff, strideUv);

        uint bitsUv = _nonZeroUv[mbX];
        DoUvTransform(bitsUv & 0xff, coeffs, 256, _reconU, uvOff, strideUv);
        DoUvTransform((bitsUv >> 8) & 0xff, coeffs, 320, _reconV, uvOff, strideUv);
    }

    /// <summary>
    /// 对应 frame_dec.c 中 i4x4 分支对 <c>top_right</c> 的处理：
    /// 右上 4 个样本取自上一宏块行的对应像素（最右列宏块则复制本行第 15 个样本），
    /// 并把这 4 个样本复制到宏块内第 3、7、11 行（4×4 子块右上边界）的同一列偏移处。
    /// </summary>
    private void PrepareTopRight(int mbX, int mbY, int yOff)
    {
        int strideY = _strideReconY;
        byte v0, v1, v2, v3;
        if (mbY > 0)
        {
            int src = yOff - strideY + 16;
            if (mbX >= _mbW - 1)
            {
                byte edge = _reconY[yOff - strideY + 15];
                v0 = v1 = v2 = v3 = edge;
            }
            else
            {
                v0 = _reconY[src];
                v1 = _reconY[src + 1];
                v2 = _reconY[src + 2];
                v3 = _reconY[src + 3];
            }

            // C 版本先写 top_right[0..3]（上一行第 16..19 列）。非末尾宏块写回的是同一批像素，
            // 幂等；末尾宏块则把上一行右侧 padding 归一化为边缘像素，否则会读到陈旧值。
            _reconY[src] = v0;
            _reconY[src + 1] = v1;
            _reconY[src + 2] = v2;
            _reconY[src + 3] = v3;
        }
        else
        {
            // 首个宏块行：C 依赖上边界统一 memset 的 127（AllocatePlanes 已填充）。
            v0 = v1 = v2 = v3 = 127;
        }

        // C 版本：top_right[BPS] = top_right[2*BPS] = top_right[3*BPS] = top_right[0]，
        // top_right 指向“上一行第 16 列”，uint32 下标 BPS 步进即跨 4 行，
        // 因此目标是本宏块的第 3、7、11 行（不是第 0、4、8 行）。
        for (int k = 1; k <= 3; k++)
        {
            int dst = yOff + (4 * k - 1) * strideY + 16;
            _reconY[dst + 0] = v0; _reconY[dst + 1] = v1; _reconY[dst + 2] = v2; _reconY[dst + 3] = v3;
        }
    }

    /// <summary>对应 frame_dec.c DoTransform：按 non_zero 码的两位选择逆变换变体。</summary>
    private static void DoTransform(uint bits, short[] coeffs, int coeffOff, byte[] dst, int off, int stride)
    {
        switch (bits >> 30)
        {
            case 3:
                Vp8Idct.TransformOne(coeffs.AsSpan(coeffOff, 16), dst, off, stride);
                break;
            case 2:
                Vp8Idct.TransformAc3(coeffs.AsSpan(coeffOff, 16), dst, off, stride);
                break;
            case 1:
                Vp8Idct.TransformDc(coeffs.AsSpan(coeffOff, 16), dst, off, stride);
                break;
            default:
                break;
        }
    }

    /// <summary>对应 frame_dec.c DoUVTransform：8 位 non_zero 码决定是否以及如何叠加色度残差。</summary>
    private static void DoUvTransform(uint bits, short[] coeffs, int coeffOff, byte[] dst, int off, int stride)
    {
        if ((bits & 0xff) == 0)
            return;
        if ((bits & 0xaa) != 0)
            Vp8Idct.TransformUv(coeffs.AsSpan(coeffOff, 64), dst, off, stride);
        else
            Vp8Idct.TransformDcUv(coeffs.AsSpan(coeffOff, 64), dst, off, stride);
    }

    private void CopyRowToOutput(int mbY)
    {
        int srcY = _curReconYBase + Pad;
        int dstY = _curOutYBase;
        int rowBytes = _mbW * 16;
        for (int j = 0; j < 16; j++)
            Array.Copy(_reconY, srcY + j * _strideReconY, _outY, dstY + j * _strideOutY, rowBytes);

        int srcUv = _curReconUvBase + Pad;
        int dstUv = _curOutUvBase;
        int uvRowBytes = _mbW * 8;
        for (int j = 0; j < 8; j++)
        {
            Array.Copy(_reconU, srcUv + j * _strideReconUv, _outU, dstUv + j * _strideOutUv, uvRowBytes);
            Array.Copy(_reconV, srcUv + j * _strideReconUv, _outV, dstUv + j * _strideOutUv, uvRowBytes);
        }
    }

    /// <summary>
    /// 对刚输出的宏块行做环内滤波（frame_dec.c FilterRow / DoFilter）。
    /// 在 out 平面上原位滤波：上方相邻行已是上一宏块行滤波后的结果，与 libwebp 的
    /// cache_y 环形缓存语义等价。
    /// </summary>
    private void FilterRow(int mbY)
    {
        if (_filterType == 0)
            return;

        int yBase = _curOutYBase;
        int uvBase = _curOutUvBase;

        for (int mbX = 0; mbX < _mbW; mbX++)
        {
            int isI4X4 = _isI4X4OfMb[mbX] ? 1 : 0;
            int segment = _segmentOfMb[mbX];
            int limit = _fLimit[segment, isI4X4];
            if (limit == 0)
                continue;

            int ilevel = _fILevel[segment, isI4X4];
            int hevThresh = _fHev[segment, isI4X4];
            bool inner = _fInner[segment, isI4X4] || _fInnerOfMb[mbX];

            int offY = yBase + mbX * 16;
            int offUv = uvBase + mbX * 8;

            if (_filterType == 1)
            {
                if (mbX > 0)
                    Vp8LoopFilter.HFilter16Simple(_outY, offY, _strideOutY, limit + 4);
                if (inner)
                    Vp8LoopFilter.HFilter16Simplei(_outY, offY, _strideOutY, limit);
                if (mbY > 0)
                    Vp8LoopFilter.VFilter16Simple(_outY, offY, _strideOutY, limit + 4);
                if (inner)
                    Vp8LoopFilter.VFilter16Simplei(_outY, offY, _strideOutY, limit);
            }
            else
            {
                if (mbX > 0)
                {
                    Vp8LoopFilter.HFilter16(_outY, offY, _strideOutY, limit + 4, ilevel, hevThresh);
                    Vp8LoopFilter.HFilter8(_outU, offUv, _strideOutUv, limit + 4, ilevel, hevThresh);
                    Vp8LoopFilter.HFilter8(_outV, offUv, _strideOutUv, limit + 4, ilevel, hevThresh);
                }
                if (inner)
                {
                    Vp8LoopFilter.HFilter16i(_outY, offY, _strideOutY, limit, ilevel, hevThresh);
                    Vp8LoopFilter.HFilter8i(_outU, offUv, _strideOutUv, limit, ilevel, hevThresh);
                    Vp8LoopFilter.HFilter8i(_outV, offUv, _strideOutUv, limit, ilevel, hevThresh);
                }
                if (mbY > 0)
                {
                    Vp8LoopFilter.VFilter16(_outY, offY, _strideOutY, limit + 4, ilevel, hevThresh);
                    Vp8LoopFilter.VFilter8(_outU, offUv, _strideOutUv, limit + 4, ilevel, hevThresh);
                    Vp8LoopFilter.VFilter8(_outV, offUv, _strideOutUv, limit + 4, ilevel, hevThresh);
                }
                if (inner)
                {
                    Vp8LoopFilter.VFilter16i(_outY, offY, _strideOutY, limit, ilevel, hevThresh);
                    Vp8LoopFilter.VFilter8i(_outU, offUv, _strideOutUv, limit, ilevel, hevThresh);
                    Vp8LoopFilter.VFilter8i(_outV, offUv, _strideOutUv, limit, ilevel, hevThresh);
                }
            }
        }
    }

    private Vp8DecodedImage CropOutput()
    {
        byte[] y = new byte[_width * _height];
        for (int r = 0; r < _height; r++)
            Array.Copy(_outY, r * _strideOutY, y, r * _width, _width);

        int cw = (_width + 1) / 2;
        int ch = (_height + 1) / 2;
        byte[] u = new byte[cw * ch];
        byte[] v = new byte[cw * ch];
        for (int r = 0; r < ch; r++)
        {
            Array.Copy(_outU, r * _strideOutUv, u, r * cw, cw);
            Array.Copy(_outV, r * _strideOutUv, v, r * cw, cw);
        }

        return new Vp8DecodedImage(_width, _height, y, u, v);
    }
}
