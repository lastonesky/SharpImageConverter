# SharpImageConverter

English | [简体中文](README.md)

Pure C# image processing and format conversion library with minimal external dependencies (does not use System.Drawing). Supports JPEG/PNG/BMP/WebP/GIF conversions (including JPEG decoding and Baseline JPEG encoding). The primary usage is via the library API; the CLI has been split into a separate project.

## Motivation

This library was originally created to address several practical issues we encountered when using existing .NET imaging libraries in production:

- Cross-platform requirements: our services need to run reliably on Linux and other non-Windows environments, so we cannot depend on `System.Drawing`, which is effectively Windows-only. On modern .NET versions it also produces many “Windows only” warnings at build time, which is undesirable for long-term maintenance.
- Licensing and cost: we want to avoid components that introduce revenue-based commercial licensing. For example, ImageSharp requires a paid license for companies with annual revenue above 1M USD, which adds uncertainty to future commercial usage.
- Stability and operability: in our production services, using SkiaSharp led to native crashes in the unmanaged layer that brought down the entire managed process and restarted the service, while leaving very little actionable information for root cause analysis. We prefer a fully managed, more predictable stack where failures are easier to diagnose.
- For internal use only, with no concurrency pressure, and capable of handling typical product images.

## Features

### JPEG
- Decode Baseline and Progressive JPEG
- Huffman decode, dequantization, integer IDCT, YCbCr to RGB
- Auto-apply EXIF Orientation (rotate/flip)
- Encode Baseline JPEG from intermediate RGB with adjustable quality
- Supports common sampling factors (e.g. 4:4:4/4:2:2/4:2:0); chroma upsampling uses nearest-neighbor resampling

### PNG
- Read:
  - Core chunks: IHDR, PLTE, IDAT, IEND
  - Transparency: parse tRNS and alpha color types (Grayscale+Alpha / Truecolor+Alpha); supports RGB24 and RGBA32 output (use RGBA APIs to preserve alpha)
  - All filters: None, Sub, Up, Average, Paeth
  - Adam7 interlacing
  - Grayscale, Truecolor, Indexed; bit depth 1/2/4/8/16 (normalized to 8-bit on conversion)
- Write:
  - Save as Truecolor PNG (RGB24) and Truecolor+Alpha PNG (RGBA32)
  - Zlib (Deflate) compression using the Up filter (per-row differencing), with SIMD acceleration applied to the Up filtering step
  - Write EXIF/iCCP/sRGB metadata when available

### BMP
- Read: uncompressed 8/24/32-bit BMP (outputs unified as RGB24)
- Write: 24-bit RGB BMP
- Automatic row alignment padding

### GIF
- Read:
  - GIF87a/GIF89a
  - LZW decode, global/local palettes
  - Transparency: parse transparent index (Graphic Control Extension); frame composition with Restore to Background/Restore to Previous disposal methods
  - Interlacing; export frames to RGB
- Write:
  - Single-frame GIF89a; Octree color quantization (24-bit RGB -> 8-bit Index)
  - LZW compression; no transparency/animation metadata (delay, loop)

### WebP
- Read/Write WebP entirely in managed C#: VP8L lossless encode/decode, lossy VP8 encoding,
  VP8/VP8L decoding, ALPH side-channel alpha, and VP8X / ANIM / ANMF animation containers
- Supports simple format (VP8/VP8L) and VP8X extended format; animations can be decoded as a whole,
  or frame-by-frame with `WebpDecoder.EnumerateFrames` (peak memory O(canvas) instead of
  O(frames × canvas)). `WebpDecoder.ReadAnimationInfo` returns canvas size / frame count / loop count
  without decoding any pixels
- ICCP / EXIF / XMP metadata chunks are read and passed through on write
- Unified decode to RGB24; select encoder based on output file extension
- WebP encode quality, lossy/lossless mode and concurrency strategy are configurable
- The library has no native dependency; algorithms and constant tables follow libwebp / RFC 6386 (see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md))

### Intermediate Format
- `ImageFrame` as the intermediate structure for format conversion, supporting `Rgb24` (default), `Bgr24`, `Bgra32` and `Rgba32` pixel formats
- Always load as RGB, then encode according to output extension; non-RGB24 frames are normalized back to RGB24 via SIMD before saving
- Provides non-destructive `ToRgb24() / ToBgr24() / ToBgra32() / ToRgba32()` conversions and a zero-allocation in-place `SwapRgbBgrInPlace()` (both 24-bit and 32-bit, swapping R/B within the same bit depth) for interop with OpenCV / camera / GPU BGR/BGRA sources

### Smart Lossy Compression (TinyPNG-style)
- One API call / one flag shrinks JPG, PNG, GIF, WebP and BMP to the smallest size that still looks identical, keeping the original format
- Quality is guarded by a **perceptual metric** (PSNR after 4×4 block averaging): it tolerates dithering grain but still catches real degradation
- PNG: quantize to a ≤256-color palette (1 byte per pixel) + Floyd–Steinberg dithering; the color count is binary-searched against the quality bar, with a lossless truecolor rewrite as fallback
- JPEG/WebP: binary-search the lowest encoding quality that still meets the bar; JPEG defaults to 4:2:0 and falls back to 4:4:4 when chroma detail demands it
- GIF: share one global palette across frames and reduce colors; animations supported (except transparent ones)
- BMP cannot be compressed, so it is converted to PNG
- See [docs/Optimize.md](docs/Optimize.md)

## What's New

- See [CHANGELOG](CHANGELOG.md) for recent updates.

## Project Layout

```
SharpImageConverter/
├── src/                         # Library (public API)
│  ├── Core/                     # Core types: Image/Configuration/pixel types/format registry
│  ├── Formats/                  # Codecs and adapters (JPEG/PNG/BMP/WebP/GIF)
│  ├── Processing/               # Mutate/Resize/Grayscale pipelines, row-streaming conversion
│  ├── Compression/              # Smart lossy optimization: quality metrics, per-format optimizers
│  ├── Metadata/                 # Metadata structures (Orientation/EXIF/ICC/DPI)
│  ├── ImageFrame.cs             # Second pixel container (BGR/BGRA + non-seekable streams)
│  └── SharpImageConverter.csproj
├── Cli/                         # Standalone CLI project (Program*.cs split by role: Parse/Process/Encode/Optimize/Bench)
│  ├── Program.cs
│  └── SharpImageConverter.Cli.csproj
├── SharpImageConverter.Tests/   # Tests (Compat/Codec/Jpeg/Optimize/Streaming/Cli)
├── docs/                        # Engineering docs (see docs/README.md)
│  ├── PerfReport.md             # Performance measurements and rejected directions
│  ├── Optimize.md               # Lossy-optimizer design and usage
│  ├── OptimizeAudit.md          # Directional audit of --optimize
│  ├── OptimizePlan.md           # --optimize improvement plan and results
│  ├── JpegAudit.md              # JPEG dead code inventory and remaining headroom
│  ├── GifFindings.md            # GIF algorithms and performance notes
│  ├── ArmFindings.md            # ARM baseline and ARM-only instruction results
│  ├── SimdPitfalls.md           # SIMD pitfalls and audit verification
│  ├── Release.md                # Release process
│  ├── Review-2026-10-30.md      # Overall improvement review (API/structure/CI issues)
│  └── reference/                # Specification source material
└── README.md / README.en.md
```

## Usage (API)

Requirements:
- **.NET SDK 10.0** (the library currently ships a single `net10.0` target; multi-targeting
  to `net8.0` is not available yet — trust `TargetFramework` in `src/SharpImageConverter.csproj`)
- Windows x64 / Linux x64 / macOS arm64 (WebP is managed code and has no native library RID restriction)

### Developing on Apple Silicon (M4)

Vectorized code maintains both x86 SSE/AVX and ARM NEON dispatch paths through one entry point
(`src/Core/SimdCompat.cs`). Daily CI runs the same fast test set on `windows-latest`,
`ubuntu-latest` and `macos-15` (arm64). On an M4 Mac mini you can verify locally with:

```bash
dotnet test --solution SharpImageConvert.slnx -c Release --filter "Category!=Slow"
bash tools/build-cli.sh osx-arm64          # ad-hoc signed; must be built on macOS
```

Capability probing and measured verdicts for ARM-only instructions are in
[docs/ArmFindings.md](docs/ArmFindings.md); read K1–K15 in
[docs/SimdPitfalls.md](docs/SimdPitfalls.md) before changing SIMD code.

## Install (NuGet)

```bash
dotnet add package SharpImageConverter
```

Namespaces:

```csharp
using SharpImageConverter.Core;
using SharpImageConverter.Processing;
```

Common examples:
- Load, process, and save (auto-sniff input format; choose encoder by output extension)

```csharp
// Load as RGB24
var image = Image.Load("input.jpg"); // API entry [Image](src/Core/Image.cs)

// Process: fit within 320x240, then grayscale
image.Mutate(ctx => ctx
    .ResizeToFit(320, 240)       // choose nearest-neighbor or bilinear via dedicated APIs
    .Grayscale());               // processing pipeline [Processing](src/Processing/Processing.cs)

// Save (encoder is selected by output extension)
Image.Save(image, "output.png");
```

- Clone and process (keep the original image unchanged)

```csharp
// Create a processed copy from an existing image
var processed = image.Clone(ctx => ctx
    .ResizeToFit(320, 240)
    .Grayscale());

// image remains unchanged, processed is the result
Image.Save(processed, "output_clone.png");
```

- RGBA mode (preserve alpha for load/save; unsupported targets automatically fall back to RGB saving)

```csharp
// Load RGBA32 (prefer native RGBA decoders when available)
var rgba = Image.LoadRgba32("input.png");
// Save to an alpha-supporting format (PNG/WebP/GIF); falls back to RGB if not supported
Image.Save(rgba, "output.webp");
```

- Stream operations:

```csharp
using SharpImageConverter; // ImageFrame

// Load from stream (auto-sniff format)
using var input = File.OpenRead("input.jpg");
var frame = ImageFrame.Load(input);

// Convert to Image<Rgb24> for processing
var image = new Image<Rgb24>(frame.Width, frame.Height, frame.Pixels);
image.Mutate(ctx => ctx.Grayscale());

// Save to stream (specify format explicitly or use ImageFrame helpers)
using var output = new MemoryStream();
// Option A: Use ImageFrame helper
new ImageFrame(image.Width, image.Height, image.Buffer).SaveAsPng(output);
// Option B: Use specific encoder
// new SharpImageConverter.Formats.PngEncoderAdapter().EncodeRgb24(output, image);
```

- Smart lossy compression (TinyPNG-style, keeps the original format):

```csharp
using SharpImageConverter.Compression;

// One-liner: writes "<name>.min.<ext>"
var result = ImageOptimizer.Optimize("photo.png");
Console.WriteLine(result);
// photo.png: 845.4 KB → 450.6 KB（省 46.7%）| PNG 调色板 256 色 + 抖动 | PSNR 36.57dB / 感知 48.51dB

// Explicit output path and preset
ImageOptimizer.Optimize("photo.jpg", "photo.small.jpg", OptimizeOptions.Aggressive);

// Fine-grained control
var options = new OptimizeOptions
{
    TargetQuality = 92,     // 0-100, higher = more conservative
    MaxColors = 128,        // PNG/GIF palette cap
    EnableDithering = true,
    StripMetadata = true,   // drop EXIF, keep ICC
    MinSavingRatio = 0.05,  // keep the original unless it saves at least 5%
};
var r = ImageOptimizer.Optimize("banner.gif", "banner.min.gif", options);
Console.WriteLine($"{r.SavedRatio:P1} / {r.Quality.PerceptualPsnr:F2} dB");
```

- Identify without decoding pixels:

```csharp
var info = Image.Identify("photo.jpg");
// info.Format (ImageFormatKind.Jpeg), info.Width/Height, info.IsProgressive,
// info.FrameCount (real GIF frame count), info.PixelCount
Console.WriteLine(info); // JPEG 4032x3024 (progressive)
```

- In-memory streams (`Image.Load(Stream)` / `Image.Save(image, Stream, ext)`):

```csharp
using var input = File.OpenRead("input.jpg");
var image = Image.Load(input);

using var output = new MemoryStream();
Image.Save(image, output, ".webp"); // encoder chosen by extension, no temp files
```

Streams must be seekable; for non-seekable network streams use `ImageFrame.Load(stream, requireComplete)`.

- Converting between the two pixel containers (zero-copy: buffer and metadata are shared):

```csharp
using SharpImageConverter;
using SharpImageConverter.Core;

ImageFrame frame = image.ToFrame();          // wraps the buffer, does not copy pixels
Image<Rgb24> back = frame.ToImage<Rgb24>();  // Rgb24 frames reuse the very same buffer

// Format changes (BGR frames, Gray8) are explicit and do copy + SIMD reorder
ImageFrame rgb = bgraFrame.ToRgb24();
```

Saving has a single implementation (`Configuration.Save(ImageFrame, path|stream, ext, SaveOptions?)`);
`ImageFrame.Save`/`SaveAs*` and `Configuration.SaveRgb24`/`SaveRgba32` all delegate to it.

## Command Line Interface (CLI)

Located in the `Cli/` directory, providing convenient format conversion and simple processing capabilities.

### Running

```bash
# Run from the Cli directory
dotnet run -- <input file or folder> [output file or folder] [operation] [options]

sic --help      # print all options (never treated as an input path)
sic --version   # print version
```

Exit codes: `0` success, `1` processing failure (including any failed file in a batch),
`2` usage error (unknown option, missing input). Unknown options are rejected instead of
being silently consumed as an output path.

**Pipes**: `-` stands for stdin/stdout. The input format is sniffed from content; the output side
must name its format with `--to` (a pipe has no filename). Bytes are identical to the file-based
output, and progress/summary lines go to stderr so stdout carries nothing but the image.

```bash
cat in.png | sic - out.jpg            # stdin -> file
sic in.png - --to webp > out.webp     # file -> stdout
sic - - --to jpg < in.png > out.jpg   # both ends piped
```

Not supported when writing to stdout: directory input, `--gif-frames`, `--json`
(rejected by the usage check with exit code 2).

### Supported Formats
- Input: .jpg/.jpeg/.png/.bmp/.webp/.gif
- Output: .jpg/.jpeg/.png/.bmp/.webp/.gif
- Detected but **not readable/writable**: TIFF, ICO/CUR. These are reported by name
  (e.g. `TIFF detected, but only JPEG / PNG / BMP / GIF / WebP are supported`) instead of a vague "unknown format".

Special cases:
- GIF → WebP: when input is animated GIF and output extension is `.webp`, encodes animated WebP (preserving frame timing and loop count where possible, including the alpha channel)
- Animated WebP input: output to `.webp` or `.gif` keeps every frame plus its duration and loop count; output to a still format (PNG/JPEG/BMP) keeps the first frame only and says so explicitly
- Frame extraction: `--gif-frames` / `--anim-frames` splits an animated GIF or WebP into a numbered image sequence

### Operations
- `resize:WxH` : Force resize to specified width (W) and height (H)
- `resizebilinear:WxH` : Resize to specified size using bilinear interpolation
- `resizefit:WxH` : Resize to fit within specified rectangle (W x H) maintaining aspect ratio
- `grayscale` : Convert to grayscale

### Options
- `--quality N` : Set JPEG encoding quality (0-100), default 75
- `--subsample 420|444` : Set JPEG chroma subsampling, default 420
- `--keep-metadata` : When recompressing JPEG, try to preserve basic EXIF/ICC metadata
- `--jpeg-debug` : Enable JPEG decoding debug output
- `--gif-frames` / `--anim-frames` : Export animated GIF or WebP frames as individual images for inspection/debugging
- `--gif-debug` : Print per-phase GIF encode/decode timings (quantize, LZW, pixel expand, ...) and throughput (Mpx/s)
- `--gif-bench N` : Repeat GIF encode/decode N times (default 5) and report min/median/avg per phase, for comparing before/after optimizations; measurement only, writes no file
- `--jpeg-progressive` : write progressive JPEG (SOF2) for normal conversion; default is baseline
- `--subsample 420/422/444` : JPEG chroma subsampling (default 420)
- `--gray` : Force grayscale output (applies to JPEG/PNG/BMP/WebP)
- `--stream` : Use streaming decode for JPEG to reduce memory usage; other formats fall back to normal decode
- `--idct int|float` : Choose JPEG IDCT implementation (integer/float), applies to JPEG decoding only

### Smart Compression Options (with `--optimize`)
- `--opt-quality N` : target quality 0-100 (default 88). 95 ≈ conservative, 88 ≈ balanced, 75 ≈ aggressive
- `--opt-webp-min N` : WebP search lower bound for small images (default 20; independent of JPEG)
- `--opt-webp-large-min N` : WebP search lower bound for images >20 MP (default 40; 20 saves ~8% at a significant time cost)
- `--max-colors N` : PNG/GIF palette size cap (default 256)
- `--no-dither` : disable dithering (PNG compares dithered and non-dithered candidates by default)
- `--opt-no-png-deflate9` : disable the final zlib 9 pass on the PNG winner (on by default for ≤8 MP)
- `--opt-no-jpeg-progressive` : disable the progressive JPEG rewrite (on by default)
- `--opt-jpeg-subsample-compare` : also search 4:2:2 / 4:4:4 after 4:2:0 meets the bar and keep the smallest (off by default; adds two full searches)
- `--opt-jpeg-trellis` : enable JPEG trellis quantization (off by default; 4–24% smaller at 2–7× encode time)
- `--memory-limit N` : memory budget in MB (default: derived from current free memory). Optimize refuses and keeps the original when over budget; plain BMP/PNG/GIF/WebP/JPEG → BMP/PNG/GIF/JPEG conversions switch to a row-streaming pipeline, otherwise fail with a clear message instead of OOM
- `--no-memory-guard` : disable the pre-decode memory estimate
- `--opt-min-ssim N` / `--opt-min-worst-ssim N` : Y-SSIM mean / worst-1% floor in percent (default 95 / 75)
- `--min-saving N` : only accept the result if it saves at least N%
  (same-format JPEG/WebP also require 10% by default via `MinLossyGainRatio`, to avoid another lossy generation for tiny gains)
- `--opt-lossy-min-gain N` : adjust that threshold (percent, default 10)
- `--opt-verbose` : print size and quality of every candidate
- `--keep-metadata` : keep metadata (by default EXIF is dropped, ICC is preserved)
- `--strict-format` : fail when the input extension contradicts the file header (exit code 1, no output written). By default the content decides how to read and the extension decides how to write, so a PNG saved as `a.jpg` is silently turned into a real JPEG by `--optimize`; this flag rejects that instead. Applies to plain conversions and `--optimize` alike.

### Folder Batch Conversion
- Recursion: `--recursive` (traverse subdirectories)
- Output format: `--to bmp|png|jpg|webp|gif` or `--out-ext .bmp|.png|.jpg|.webp|.gif` (also honored for single-file input)
- Parallelism: `--parallel N` (directory mode; **the default is chosen from the batch's formats**, and an explicit value always wins)
  - The codecs are already internally multi-stage parallel pipelines (three chained `Task.Run` stages for JPEG encoding, plus block/MCU-row `Parallel.For` passes), so fanning out files by logical CPU count oversubscribes by N × internal parallelism. Measured on 8 × 2048² images with `--optimize`: `--parallel 2` = 3026 ms, `4` = 12548 ms, `8` = 13863 ms ⇒ **JPEG batches use 2** (4 is a 4.1x cliff).
  - PNG/GIF/WebP have no such cliff (same batch: `png` 4 = 3069 ms, `gif` 4 = 2182 ms, `webp` 8 = 6926 ms), so **non-JPEG batches widen to 4**.
  - **One exception**: `--optimize` for WebP already saturates the candidates internally (libwebp encoding is single-threaded, so candidate parallelism is its only multi-core lever), therefore the outer level stays at 1 to avoid stacking with the inner one.
- Skip existing: `--skip-existing` (skip if target file already exists)
- Output control:
  - `--quiet`: no progress or summary lines; errors still go to stderr (exit-code semantics unchanged).
  - `-`: standard input or standard output (positional). Output requires `--to`; mutually exclusive with `--json`, directory input and `--gif-frames`.
  - `--json`: print a **single JSON object** to stdout (per-file input/output paths, byte counts, quality metrics and failure reasons) and suppress the human-readable progress lines. Output is always UTF-8. Diagnostic output such as `--gif-bench` / `--jpeg-bench` is unaffected.
- Output location: when the second argument is a folder, preserves the relative structure of the source directory; if not specified, outputs next to the source files
- Default extension: `.png` when no operation; `.bmp` when operations are present; explicit `--to/--out-ext` takes precedence

> Combining `--optimize` with `--to` performs **convert + smart compression in one pass**: the output is written in the
> target format at its smallest size, so you no longer need to convert first and then optimize the result.
> An explicit output path with a different extension (`photo.jpg out.webp --optimize`) triggers the same path.
> The quality floor is measured against the **original** image and only one encode generation is applied, so it is
> higher quality than the two-lossy-generation chain of "convert, then optimize the converted file".
### Examples

```bash
# Convert format
dotnet run -- input.png output.jpg

# Resize and convert
dotnet run -- input.jpg output.png resize:800x600

# Resize to fit and set JPEG quality
dotnet run -- big.png thumb.jpg resizefit:200x200 --quality 90

# Batch: convert entire folder to PNG (default)
dotnet run -- d:\images

# Batch: specify output folder with recursion
dotnet run -- d:\images d:\out --recursive

# Batch: set output format to BMP and parallelism
dotnet run -- d:\images d:\out --to bmp --parallel 8

# Batch: skip existing files
dotnet run -- d:\images d:\out --skip-existing

# Smart compression: writes photo.min.png
dotnet run -- photo.png --optimize

# Smart compression: explicit output, aggressive preset, verbose candidates
dotnet run -- photo.jpg photo.small.jpg --optimize --opt-quality 75 --opt-verbose

# Smart compression: whole site
dotnet run -- d:\site d:\site-min --optimize --recursive --parallel 8

# Convert + compress in one pass: JPEG to the smallest possible WebP
dotnet run -- photo.jpg --to webp --optimize

# Convert + compress a whole folder to WebP
dotnet run -- d:\images d:\out --to webp --optimize --recursive
```

## License

This project is licensed under the [MIT + NO CLAUDE License (MITNC-1.0)](LICENSE), which includes an exclusion for Anthropic and its affiliates covering use, training, evaluation, and related activities (SPDX: `LicenseRef-MITNC-1.0`). This is not an OSI-approved open source license; please read the full terms before use.

> Position statement: The following companies and their affiliates are **not welcome** to use this project: Tencent (腾讯), Huawei (华为), Alibaba (阿里巴巴), ByteDance (字节跳动), Baidu (百度), Meituan (美团), JD.com / JD (京东), Xiaomi (小米), Sina (新浪), Youku (优酷), iQIYI (爱奇艺). This is the author's personal position and does not constitute a license term or a legal restriction — except for the Excluded Parties defined in Section 2 of the license, the license is open to other users, and the author has neither the time nor resources to pursue enforcement.
