namespace Eleris.RawNet;

/// <summary>
/// What a raw file says about the shot and about its raw image, read without decoding any pixel. A value the file does not
/// hold, or holds in a form the library cannot read, is null.
/// </summary>
public sealed record RawMetadata
{
    // The serial number identifies a body: ToString, which logs and debuggers call, leaves it out.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Make = {Make}, Model = {Model}, Iso = {Iso}, ExposureTimeSeconds = {ExposureTimeSeconds}, ");
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"ImageWidth = {ImageWidth}, ImageHeight = {ImageHeight}, CfaPattern = {CfaPattern}, BitsPerSample = {BitsPerSample}, ");
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Compression = {Compression}");
        return true;
    }

    /// <summary>The media type of the file, see <see cref="RawMediaTypes"/>.</summary>
    public required string MediaType { get; init; }

    /// <summary>The manufacturer as written in the file, for example "NIKON CORPORATION".</summary>
    public required string Make { get; init; }

    /// <summary>The camera model as written in the file, for example "NIKON Z 6".</summary>
    public required string Model { get; init; }

    /// <summary>The serial number of the camera body, or null. It identifies the body: it is not part of <see cref="object.ToString"/>.</summary>
    public string? SerialNumber { get; init; }

    /// <summary>The firmware or software version written by the camera, or null.</summary>
    public string? Software { get; init; }

    /// <summary>The model of the lens, or null.</summary>
    public string? LensModel { get; init; }

    /// <summary>The focal length in millimetres, or null.</summary>
    public double? FocalLengthMillimetres { get; init; }

    /// <summary>The aperture as an f-number (1.8 for f/1.8), or null.</summary>
    public double? FNumber { get; init; }

    /// <summary>The exposure time in seconds, or null.</summary>
    public double? ExposureTimeSeconds { get; init; }

    /// <summary>The ISO speed, or null.</summary>
    public int? Iso { get; init; }

    /// <summary>
    /// The date and time of the shot as the camera clock showed them (its <see cref="DateTime.Kind"/> is
    /// <see cref="DateTimeKind.Unspecified"/>), or null. Use <see cref="CaptureUtcOffset"/> to place it on the UTC timeline.
    /// </summary>
    public DateTime? CaptureDateTime { get; init; }

    /// <summary>The offset of the camera clock from UTC when the file records it, or null when it is not known.</summary>
    public TimeSpan? CaptureUtcOffset { get; init; }

    /// <summary>The number of times the shutter had been released when the shot was taken, or null.</summary>
    public long? ShutterCount { get; init; }

    /// <summary>The width in pixels of the raw image, margins included.</summary>
    public required int ImageWidth { get; init; }

    /// <summary>The height in pixels of the raw image, margins included.</summary>
    public required int ImageHeight { get; init; }

    /// <summary>
    /// The part of the raw image that holds the picture, in pixels of the raw image (the rest being the margins of the sensor).
    /// For a NEF, the area the camera recorded in its MakerNote (for a Nikon Z 6 in full-frame mode). For a CR2, the borders the Canon MakerNote records for the sensor (SensorInfo) when the sensor image it describes has the size of the raw image. For a DNG, the default crop
    /// (DefaultCropOrigin and DefaultCropSize, which the file counts from the top-left corner of its ActiveArea) when it is made of
    /// whole pixels and fits in the image, else the ActiveArea tag of the file: it is the crop placed in the image, so the masked
    /// pixels and the margins of the sensor lie outside it. When the file records none, or an area that does
    /// not fit in the image, it is the whole image.
    /// </summary>
    public required RawRectangle ActiveArea { get; init; }

    /// <summary>The black level the camera recorded for the four photosites of the colour filter pattern, or null when the file holds none, or holds one that does not fit the samples of the image. For a NEF it is only read for a red, green, green, blue pattern and 12 or 14 bit samples (the record counts in 14 bit units: for 12 bit samples it is divided by four, and a value that is not a multiple of four is no black level), the layouts checked on camera files: for any other the order of the four values and their scale are not established. For a DNG it is the BlackLevel tag (a single value, or 2 x 2 values; its default of 0 when the tag is absent), rounded to whole numbers and placed from the top-left pixel of the raw image; it is null when the file holds a level that varies by column or row (BlackLevelDeltaH or BlackLevelDeltaV) or a pattern of another size.</summary>
    public RawBlackLevel? BlackLevel { get; init; }

    /// <summary>The as-shot white balance (for a DNG, the inverses of the AsShotNeutral tag): the multipliers the camera would apply to the samples of each channel (read from the plain record of the Nikon MakerNote, the record holds them in the order red, blue, green, green), or null when the file holds none or one that is not plausible. For a CR2, the as-shot levels of the ColorData record of the Canon MakerNote divided by the mean of its two green levels, for the layouts of the record checked on files; null for any other. The order of the red and blue values of the record is the documented one; it cannot be checked on near-neutral files. The samples are not changed by it.</summary>
    public RawWhiteBalance? WhiteBalance { get; init; }

    /// <summary>
    /// The saturation level of the samples, in the units of the decoded samples (after the linearization table of a DNG, if any):
    /// the WhiteLevel tag of a DNG, or its default of <c>2^bits - 1</c> when the file has none. Null for a NEF, which the library does not read it from.
    /// </summary>
    public int? WhiteLevel { get; init; }

    /// <summary>The colour filter pattern from the top-left pixel of the raw image (not of the active area). <see cref="Eleris.RawNet.CfaPattern.Unknown"/> when the pattern is not a 2 x 2 one of red, green and blue photosites (a 6 x 6 pattern, for instance), or the image is not a mosaic. For a CR2 the file does not store it: it is given for the bodies (model and raw size) on which it was established on a file, and is Unknown for any other.</summary>
    public required CfaPattern CfaPattern { get; init; }

    /// <summary>The number of bits of a sample of the raw image. For a DNG with a linearization table, the number of bits of the linearized samples, which the decoding returns.</summary>
    public required int BitsPerSample { get; init; }

    /// <summary>How the samples are stored.</summary>
    public required RawCompression Compression { get; init; }

    /// <summary>The TIFF compression code stored in the file, whether or not the library decodes it.</summary>
    public required int CompressionCode { get; init; }
}
