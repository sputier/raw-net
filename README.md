# Eleris.RawNet

A pure managed .NET library to read the raw files of digital cameras. The supported formats are the **Nikon NEF** of the
Z 6 and the **Adobe DNG** (uncompressed and lossless JPEG samples): metadata without decoding any pixel, the embedded JPEG preview, and the raw sensor mosaic with what is needed to process
it (colour filter pattern, active area, black level, as-shot white balance). The sister library of
[Eleris.FitsNet](https://github.com/sputier/fits-net) and [Eleris.TiffNet](https://github.com/sputier/tiff-net).

**Status: first release (0.1.0).** The API is not stable before 1.0. The roadmap is in the
[issues](https://github.com/sputier/raw-net/issues).

Targets: net10.0, no dependency, no native code, compatible with trimming and NativeAOT.

## Goals

- **Fast metadata**: capture date and time, exposure, ISO, camera, lens, image size and colour filter pattern, read without
  decoding the pixels.
- **The raw mosaic as integers**, unscaled, with the active area, the black level and the white balance as shot.
- **The embedded preview**, cheaply.
- **Typed errors**: an unsupported camera, an unsupported compression or a damaged file fails with a `RawException`, never
  with an unrelated exception, and a hostile file cannot exhaust the memory of the application.
- **Speed**: allocation budgets and timings are tested, and measured with BenchmarkDotNet (in `benchmarks/`, never part of the
  package).

## Usage

```csharp
using Eleris.RawNet;

// Only the structure of the file is read, a few small reads: no pixel is decoded.
using RawFile file = RawFile.Open("DSC_0001.NEF");
RawMetadata m = file.Metadata;
Console.WriteLine($"{m.Model}, ISO {m.Iso}, {m.ExposureTimeSeconds} s, {m.ImageWidth} x {m.ImageHeight}, {m.CfaPattern}");
```

`RawFile.ReadMetadata(path)` does the same and closes the file. A file that is not a NEF or a DNG, comes from another maker (for a NEF) or is damaged
fails with a `RawException` (`UnsupportedFormatException`, `UnsupportedCameraException`, `CorruptRawFileException`...), and with
nothing else; an unreadable file fails with the usual `IOException`.

The embedded JPEG previews are read the same way, without decoding anything:

```csharp
byte[]? jpeg = file.ReadPreviewJpeg();                      // the largest preview, null if the file has none
if (file.Previews.Count > 0)
{
    byte[] buffer = new byte[file.Previews[0].ByteCount];     // or into your own buffer, without allocating
    int written = file.ReadPreviewJpeg(file.Previews[0], buffer);
}
```

The raw image is decoded to its mosaic of 16-bit samples, unscaled (uncompressed, and the lossless Nikon compression of 12 and 14 bit images of a NEF; uncompressed and lossless JPEG 8 to 16 bit mosaics of a DNG):

```csharp
RawImage image = file.Decode();                              // image.Mosaic, Width, Height, ActiveArea, CfaPattern
ushort[] mine = new ushort[m.ImageWidth * m.ImageHeight];
file.Decode(mine);                                           // or into a buffer you reuse
```

The black level, the white level (a DNG only) and the as-shot white balance are on the metadata and on the image (`m.BlackLevel`, `m.WhiteLevel`, `m.WhiteBalance`, `image.BlackLevel`, `image.WhiteLevel`, `image.WhiteBalance`); they are not applied to the samples.

## What is supported

- **Nikon Z 6 NEF**: metadata, the embedded JPEG previews, the raw mosaic when it is uncompressed or lossless-compressed (12 and 14 bits), the black level (red, green, green, blue pattern, 14 bits) and the as-shot white balance of the plain record. Checked on 570 real files of a Z 6 (all of them lossless-compressed, 14 bits); the uncompressed and 12 bit paths are checked with synthetic files only.
- **Adobe DNG** (any maker): metadata (from the Exif directory or from the first directory), the JPEG previews, and the raw mosaic when it is uncompressed or lossless JPEG (compression 7, ITU-T T.81 process 14), of 8 to 16 bits, in strips or tiles (the frame of a JPEG stream may be shaped otherwise than its tile, with 2 or 4 components per pixel: only the number of samples must match). The black level (a single value or a 2 x 2 pattern, none when it varies by column or row), the white level (the tag, or its default), the as-shot white balance (inverse of `AsShotNeutral`), the active area (the default crop when it fits, else `ActiveArea`) and the colour filter pattern (a 2 x 2 pattern is named, any other, such as a 6 x 6 one, is `CfaPattern.Unknown` and still decodes) are reported from the top-left pixel of the raw image. When the file has a `LinearizationTable`, `Decode` applies it (it is the first step of the processing model of the specification, and the black and white levels are in its units; a stored value beyond the end of the table takes the last entry), so `BitsPerSample` is then the size of the linearized samples. The `OpcodeList`s (lens shading maps, bad pixel maps...) are not applied. Checked on the public raw.pixls.us collection: every uncompressed or lossless JPEG mosaic of 8 to 16 bits decodes (49 of the 59 files). **Not decoded**: the lossy compressions (JPEG that is not lossless, the lossy DNG, deflate; `Decode` throws `UnsupportedCompressionException`), and the LinearRaw, multi-sample and floating point images (`UnsupportedFormatException`); these files still open and give their metadata and previews.
- **Not yet**: the lossy compression, the white level of a NEF, the white balance of the scrambled record, other bodies and other makers. Each has an [issue](https://github.com/sputier/raw-net/issues); a file that needs one of them fails with a typed `RawException`, or gives a null value, never a wrong one.

## Build and test

You need the .NET SDK pinned by [`global.json`](global.json).

```shell
dotnet build Eleris.RawNet.slnx -c Release
dotnet test Eleris.RawNet.slnx -c Release
dotnet format Eleris.RawNet.slnx --verify-no-changes     # the style of .editorconfig, checked in CI
```

The tests build their own small synthetic NEF files (`tests/Eleris.RawNet.Tests/Synthetic`): no camera file is stored in the
repository. Tests that read real files are optional and read-only; they run only when the environment variable
`RAWNET_SAMPLES_DIR` names a folder of files, and are reported as skipped otherwise.

Benchmarks:

```shell
dotnet run -c Release --project benchmarks/Eleris.RawNet.Benchmarks -- --filter "*"
```

## Contributing, security, licence

Bug reports and pull requests are welcome: see [CONTRIBUTING.md](CONTRIBUTING.md) and the
[code of conduct](CODE_OF_CONDUCT.md). To report a vulnerability (a file that crashes the library, exhausts its memory or
blocks it), follow [SECURITY.md](SECURITY.md) and do not open a public issue. Eleris.RawNet is released under the
[MIT licence](LICENSE). The format knowledge comes from public documentation of TIFF, Exif and the Nikon format, and from
observation of files; no code of other raw decoders is copied.
