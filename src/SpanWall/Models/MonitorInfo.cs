namespace SpanWall.Models;

/// <summary>
/// Represents an active Windows display monitor with pixel geometry and physical dimensions.
/// </summary>
public sealed record MonitorInfo
{
    /// <summary>COM IDesktopWallpaper device interface path.</summary>
    public required string DevicePath { get; init; }

    /// <summary>Human-friendly monitor name resolved from EDID/WMI or fallback label.</summary>
    public required string FriendlyName { get; init; }

    /// <summary>EDID monitor hardware code (e.g. LEN68C7, AOCB405).</summary>
    public string EdidCode { get; init; } = string.Empty;

    /// <summary>Zero-based left-to-right display index assigned by SpanWall.</summary>
    public int Index { get; init; }

    /// <summary>Whether this display is the primary Windows monitor (origin 0,0).</summary>
    public bool IsPrimary { get; init; }

    public int Left { get; init; }
    public int Top { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>Physical panel width in centimeters (EDID WMI or 96-DPI fallback).</summary>
    public double PhysicalWidthCm { get; init; }

    /// <summary>Physical panel height in centimeters (EDID WMI or 96-DPI fallback).</summary>
    public double PhysicalHeightCm { get; init; }

    /// <summary>True when physical dimensions came from monitor EDID rather than 96-DPI estimate.</summary>
    public bool HasRealPhysicalSize { get; init; }

    /// <summary>Optional pixel-space vertical offset calibration for this monitor.</summary>
    public double UserVerticalOffsetPx { get; init; }

    public int Right => Left + Width;
    public int Bottom => Top + Height;
    public string ResolutionLabel => $"{Width}×{Height}";
    public string PhysicalSizeLabel => $"{PhysicalWidthCm:0.#} × {PhysicalHeightCm:0.#} cm";
}
