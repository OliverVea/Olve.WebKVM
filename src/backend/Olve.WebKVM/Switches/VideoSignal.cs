using System.Text.Json.Serialization;

namespace Olve.WebKVM.Switches;

/// <summary>How the pixels' colour is sent (the AVI InfoFrame's Y1Y0, 0 to 3).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ColorFormat>))]
public enum ColorFormat
{
    Rgb,
    YCbCr422,
    YCbCr444,
    YCbCr420,
}

/// <summary>How an HDMI link carries the picture: TMDS (HDMI 2.0 and older) or FRL (HDMI 2.1).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LinkMode>))]
public enum LinkMode
{
    Tmds,
    Frl,
}

[JsonConverter(typeof(JsonStringEnumConverter<QuantizationRange>))]
public enum QuantizationRange
{
    Full,
    Limited,
}

[JsonConverter(typeof(JsonStringEnumConverter<DynamicRange>))]
public enum DynamicRange
{
    Sdr,
    Hdr10,
    Hlg,
}

public sealed record Resolution(int Width, int Height);

/// <summary>A CTA-861 video code's picture: its resolution and refresh rate.</summary>
public sealed record VideoTiming(Resolution Resolution, int RefreshHz);

/// <summary>
/// An HDMI signal as a switch's serial log last told it; a null field is one the log hasn't told. The KC-KVM842's log
/// never tells the quantization range or the dynamic range, so they aren't kept.
/// </summary>
public sealed record VideoSignal(int? Vic, ColorFormat? ColorFormat, int? ColorDepth, LinkMode? Link, int? FrlRate, bool? Dsc)
{
    public static readonly VideoSignal Unknown = new(null, null, null, null, null, null);

    /// <summary>The picture <see cref="Vic"/> stands for; null when it is unknown or outside the table.</summary>
    public VideoTiming? Timing => Vic is { } vic ? VideoCodes.Find(vic) : null;

    /// <summary>
    /// The active input's signal: its own link, FRL rate and DSC (the link from the PC), and the picture from the
    /// output, which carries it.
    /// </summary>
    public static VideoSignal Active(VideoSignal input, VideoSignal output) =>
        new(output.Vic ?? input.Vic, output.ColorFormat, output.ColorDepth, input.Link, input.FrlRate, input.Dsc);
}

/// <summary>The CTA-861 video codes a KVM is likely to carry, with their picture; any other code reads unknown.</summary>
public static class VideoCodes
{
    private static readonly Dictionary<int, VideoTiming> Table = new()
    {
        [1] = new(new(640, 480), 60),
        [2] = new(new(720, 480), 60),
        [3] = new(new(720, 480), 60),
        [4] = new(new(1280, 720), 60),
        [16] = new(new(1920, 1080), 60),
        [17] = new(new(720, 576), 50),
        [18] = new(new(720, 576), 50),
        [19] = new(new(1280, 720), 50),
        [31] = new(new(1920, 1080), 50),
        [32] = new(new(1920, 1080), 24),
        [33] = new(new(1920, 1080), 25),
        [34] = new(new(1920, 1080), 30),
        [63] = new(new(1920, 1080), 120),
        [64] = new(new(1920, 1080), 100),
        [93] = new(new(3840, 2160), 24),
        [94] = new(new(3840, 2160), 25),
        [95] = new(new(3840, 2160), 30),
        [96] = new(new(3840, 2160), 50),
        [97] = new(new(3840, 2160), 60),
        [98] = new(new(4096, 2160), 24),
        [99] = new(new(4096, 2160), 25),
        [100] = new(new(4096, 2160), 30),
        [101] = new(new(4096, 2160), 50),
        [102] = new(new(4096, 2160), 60),
        [114] = new(new(3840, 2160), 48),
        [117] = new(new(3840, 2160), 100),
        [118] = new(new(3840, 2160), 120),
    };

    public static VideoTiming? Find(int vic) => Table.GetValueOrDefault(vic);
}
