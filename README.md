# Eleris.RawNet

A pure managed .NET library to read the raw files of digital cameras. The supported formats are the **Nikon NEF** (the Z 6 and many
other bodies), the **Adobe DNG** (uncompressed and lossless JPEG samples), the **Sony ARW** (the block compression and the lossless compression) and the **Canon CR2**: metadata without decoding any pixel, the embedded JPEG preview, and the raw sensor mosaic with what is needed to process
it (colour filter pattern, active area, black level, as-shot white balance). The sister library of
[Eleris.FitsNet](https://github.com/sputier/fits-net) and [Eleris.TiffNet](https://github.com/sputier/tiff-net).

**Status: 0.2.0.** The API is not stable before 1.0. The roadmap is in the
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

`RawFile.ReadMetadata(path)` does the same and closes the file. A file that is not a NEF, a DNG, an ARW or a CR2, comes from another maker (for a NEF or a CR2) or is damaged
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

The raw image is decoded to its mosaic of 16-bit samples, unscaled (uncompressed, and the lossless and lossy Nikon compressions of 12 and 14 bit images of a NEF (the lossy ones are returned linearized); uncompressed and lossless JPEG 8 to 16 bit mosaics of a DNG; the block compression and the lossless compression of a Sony ARW):

```csharp
RawImage image = file.Decode();                              // image.Mosaic, Width, Height, ActiveArea, CfaPattern
ushort[] mine = new ushort[m.ImageWidth * m.ImageHeight];
file.Decode(mine);                                           // or into a buffer you reuse
```

The black level, the white level (a DNG only) and the as-shot white balance are on the metadata and on the image (`m.BlackLevel`, `m.WhiteLevel`, `m.WhiteBalance`, `image.BlackLevel`, `image.WhiteLevel`, `image.WhiteBalance`); they are not applied to the samples.

## What is supported

- **Nikon NEF**: metadata, the embedded JPEG previews, the raw mosaic when it is uncompressed, lossless-compressed or lossy-compressed (types 1 and 2; 12 and 14 bits; the linearization curve of the lossy ones is applied, so the samples are in linear units), the black level (red, green, green, blue pattern, 12 and 14 bits) and the as-shot white balance of the plain record. Checked on 570 real files of a Z 6 (all lossless-compressed, 14 bits) and on 139 public-domain files of about 80 Nikon bodies, little-endian and big-endian (12 and 14 bits, uncompressed, lossless, lossy type 1 and 2): every file that is decoded has all its samples in range and a smooth image, its stream ends at the end of its strip, and the downscaled mosaic correlates with the embedded preview.
- **Refused with a typed `RawException`**: the small raw and high efficiency modes, the 8-bit compressed modes, the packed formats of the latest bodies that carry no compression record, and the uncompressed images of the Coolpix bodies that store two fields (even rows, then odd rows), and the film scanners. A body that stores the colour filter in a pattern other than a 2 x 2 red, green, blue one decodes with `CfaPattern.Unknown`.
- **Adobe DNG** (any maker): metadata (from the Exif directory or from the first directory), the JPEG previews, and the raw mosaic when it is uncompressed or lossless JPEG (compression 7, ITU-T T.81 process 14), of 8 to 16 bits, in strips or tiles (the frame of a JPEG stream may be shaped otherwise than its tile, with 2 or 4 components per pixel: only the number of samples must match). The black level (a single value or a 2 x 2 pattern, none when it varies by column or row), the white level (the tag, or its default), the as-shot white balance (inverse of `AsShotNeutral`), the active area (the default crop when it fits, else `ActiveArea`) and the colour filter pattern (a 2 x 2 pattern is named, any other, such as a 6 x 6 one, is `CfaPattern.Unknown` and still decodes) are reported from the top-left pixel of the raw image. When the file has a `LinearizationTable`, `Decode` applies it (it is the first step of the processing model of the specification, and the black and white levels are in its units; a stored value beyond the end of the table takes the last entry), so `BitsPerSample` is then the size of the linearized samples. The `OpcodeList`s (lens shading maps, bad pixel maps...) are not applied. Checked on the public raw.pixls.us collection: every uncompressed or lossless JPEG mosaic of 8 to 16 bits decodes (49 of the 59 files). **Not decoded**: the lossy compressions (JPEG that is not lossless, the lossy DNG, deflate; `Decode` throws `UnsupportedCompressionException`), and the LinearRaw, multi-sample and floating point images (`UnsupportedFormatException`); these files still open and give their metadata and previews.
- **Sony ARW**: metadata (from the first directory and its Exif directory), the JPEG previews, and the raw mosaic when it uses the Sony block compression (TIFF compression 32767, one byte per pixel: blocks of 16 pixels with their largest and smallest value and 7 bit differences, then the tone curve of the tag `0x7010`, which turns the 11 bit values into linear samples of 14 bits: `BitsPerSample` is 14 even when the file says 12, and a value above 16383 is set to 16383) or the lossless compression (compression 7, 512 by 512 tiles of lossless JPEG with four components per 2 x 2 block, reusing the lossless JPEG decoder). The black level (tag `0x7310`), the white level (tag `WhiteLevel`), the as-shot white balance (tag `0x7313`, in 1/1024 units, in the order red, green, green, blue) and the active area (the `DefaultCropOrigin` and `DefaultCropSize` tags) are reported only when the file holds them in plain form, which is the case for the bodies of the last years: older bodies do not write these tags (they keep the values in a private block that the library does not read), so these values are null for them (they are never guessed). Checked on 63 public files of many bodies: 54 decode (53 of the block format, 1 lossless) (greens of a 2 x 2 block with the same mean, smooth images, downscaled decodes that match the preview); the black level, the white level and the order of the white balance were checked on the files that hold them. **Not yet**: the older variable length variant of the oldest bodies (`UnsupportedCompressionException`), the lossy compression of the newest bodies (`UnsupportedCompressionException`, code 32766), the uncompressed variant (no file to check it on, so it is refused, not guessed), and the files that do not hold a colour filter array mosaic or describe the raw image in their first directory (`UnsupportedFormatException` when opened).
- **Canon CR2** (the TIFF based format of the DSLR, mirrorless and compact bodies, version 2): metadata (Exif, serial number, lens), the JPEG previews (the full size one and the thumbnail), the active area (the borders of the Canon sensor record), the as-shot white balance (the levels of the ColorData record, for the layouts checked on files), and the raw mosaic: the lossless JPEG stream is decoded with the column slices of the Canon format, 12 and 14 bits, unscaled (black and white levels are not applied). The colour filter pattern is not stored in the file: it is given for the bodies (model and raw size) on which it was established on a file, with a margin of certainty (red, green, green, blue for most, green, blue, red, green for two sensor families), and is `CfaPattern.Unknown` for any other body. The black level, the white level and the shutter count are null: they could not be established on files. The sRAW and mRAW images (YCbCr, subsampled) open with their metadata and `Decode` throws `UnsupportedFormatException`. Checked on 71 public-domain files of many Canon bodies: 51 RAW mosaics decode (samples in range, the stream ends exactly at the end of its strip, the two greens of a block have equal means, the image is smooth across the borders of the slices and correlates with the preview), 16 sRAW and mRAW are refused, one file is a DNG and three are not TIFF files (all refused with a typed exception). A 18 megapixel image decodes in about 235 ms from memory, without allocating.
- **Not yet**: the lossy compression of the Sony ARW (above) and of other makers, the white level of a NEF, the white balance of the scrambled record, other bodies and other makers. Each has an [issue](https://github.com/sputier/raw-net/issues); a file that needs one of them fails with a typed `RawException`, or gives a null value, never a wrong one.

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
