using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using SpanWall.Interop;
using SpanWall.Models;

namespace SpanWall.Services;

/// <summary>
/// Discovers active displays from Windows COM IDesktopWallpaper and enriches them
/// with physical panel dimensions and friendly model names from WMI EDID tables.
/// </summary>
public sealed partial class MonitorService
{
    private readonly IWallpaperApplier _applier;

    private sealed record WmiDisplayMetadata(string Key, string EdidCode, double WidthCm, double HeightCm, string FriendlyName);

    public MonitorService(IWallpaperApplier applier)
    {
        _applier = applier;
    }

    public IReadOnlyList<MonitorInfo> DetectMonitors(IReadOnlyDictionary<string, double>? verticalOffsetsMm = null)
    {
        IReadOnlyList<ActiveMonitorRaw> rawMonitors = _applier.GetActiveMonitors();
        Dictionary<string, WmiDisplayMetadata> wmiByKey = QueryWmiMetadata();

        List<ActiveMonitorRaw> sorted = rawMonitors
            .OrderBy(m => m.Bounds.Left)
            .ThenBy(m => m.Bounds.Top)
            .ToList();

        var result = new List<MonitorInfo>(sorted.Count);
        for (int i = 0; i < sorted.Count; i++)
        {
            ActiveMonitorRaw raw = sorted[i];
            (string key, string edidCode) = ExtractKeyFromComDevicePath(raw.DevicePath);

            double physW;
            double physH;
            bool hasRealSize = false;
            string friendly = string.Empty;

            if (!string.IsNullOrEmpty(key) && wmiByKey.TryGetValue(key, out WmiDisplayMetadata? wmi))
            {
                if (wmi.WidthCm > 1 && wmi.HeightCm > 1)
                {
                    physW = wmi.WidthCm;
                    physH = wmi.HeightCm;
                    hasRealSize = true;
                }
                else
                {
                    (physW, physH) = EstimatePhysicalCm(raw.Bounds.Width, raw.Bounds.Height);
                }

                friendly = !string.IsNullOrWhiteSpace(wmi.FriendlyName)
                    ? wmi.FriendlyName
                    : (!string.IsNullOrEmpty(edidCode) ? edidCode : $"Display {i + 1}");
            }
            else
            {
                (physW, physH) = EstimatePhysicalCm(raw.Bounds.Width, raw.Bounds.Height);
                friendly = !string.IsNullOrEmpty(edidCode) ? edidCode : $"Display {i + 1}";
            }

            bool isPrimary = raw.Bounds.Left == 0 && raw.Bounds.Top == 0;
            double offsetMm = 0;
            if (verticalOffsetsMm is not null && verticalOffsetsMm.TryGetValue(raw.DevicePath, out double mm))
            {
                offsetMm = mm;
            }

            double pxPerMm = physH > 0 ? raw.Bounds.Height / (physH * 10.0) : 0;

            result.Add(new MonitorInfo
            {
                DevicePath = raw.DevicePath,
                FriendlyName = friendly,
                EdidCode = edidCode,
                Index = i,
                IsPrimary = isPrimary,
                Left = raw.Bounds.Left,
                Top = raw.Bounds.Top,
                Width = raw.Bounds.Width,
                Height = raw.Bounds.Height,
                PhysicalWidthCm = physW,
                PhysicalHeightCm = physH,
                HasRealPhysicalSize = hasRealSize,
                UserVerticalOffsetPx = offsetMm * pxPerMm
            });
        }

        return result;
    }

    internal static (string Key, string EdidCode) ExtractKeyFromComDevicePath(string devicePath)
    {
        if (string.IsNullOrWhiteSpace(devicePath))
        {
            return (string.Empty, string.Empty);
        }

        // Example: \\?\DISPLAY#LEN68C7#5&3b6918a&0&UID8449#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}
        string trimmed = devicePath.StartsWith(@"\\?\", StringComparison.Ordinal)
            ? devicePath[4..]
            : devicePath;
        string[] parts = trimmed.Split('#', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3 && parts[0].Equals("DISPLAY", StringComparison.OrdinalIgnoreCase))
        {
            string edid = parts[1].ToUpperInvariant();
            string instance = parts[2].ToUpperInvariant();
            return ($"{edid}|{instance}", edid);
        }

        return (string.Empty, string.Empty);
    }

    internal static (string Key, string EdidCode) ExtractKeyFromWmiInstanceName(string instanceName)
    {
        if (string.IsNullOrWhiteSpace(instanceName))
        {
            return (string.Empty, string.Empty);
        }

        // Example: DISPLAY\LEN68C7\5&3b6918a&0&UID8449_0
        string[] parts = instanceName.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3 && parts[0].Equals("DISPLAY", StringComparison.OrdinalIgnoreCase))
        {
            string edid = parts[1].ToUpperInvariant();
            string instance = TrailingWmiSuffixRegex().Replace(parts[2], string.Empty).ToUpperInvariant();
            return ($"{edid}|{instance}", edid);
        }

        return (string.Empty, string.Empty);
    }

    private static (double WidthCm, double HeightCm) EstimatePhysicalCm(int widthPx, int heightPx)
    {
        // Standard 96 DPI fallback: 1 inch = 2.54 cm.
        return (widthPx / 96.0 * 2.54, heightPx / 96.0 * 2.54);
    }

    private static Dictionary<string, WmiDisplayMetadata> QueryWmiMetadata()
    {
        var map = new Dictionary<string, WmiDisplayMetadata>(StringComparer.OrdinalIgnoreCase);

        var friendlyNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var idSearcher = new ManagementObjectSearcher(@"root\wmi", "SELECT InstanceName, UserFriendlyName, ManufacturerName FROM WmiMonitorID");
            foreach (ManagementObject obj in idSearcher.Get())
            {
                string instanceName = obj["InstanceName"]?.ToString() ?? string.Empty;
                (string key, string edid) = ExtractKeyFromWmiInstanceName(instanceName);
                if (string.IsNullOrEmpty(key))
                {
                    continue;
                }

                string friendly = DecodeUShortString(obj["UserFriendlyName"] as ushort[]);
                if (string.IsNullOrWhiteSpace(friendly))
                {
                    friendly = edid;
                }
                friendlyNames[key] = friendly;
            }
        }
        catch
        {
            // WMI monitor ID table may be unavailable under virtualized or headless sessions.
        }

        try
        {
            using var sizeSearcher = new ManagementObjectSearcher(@"root\wmi", "SELECT InstanceName, MaxHorizontalImageSize, MaxVerticalImageSize FROM WmiMonitorBasicDisplayParams");
            foreach (ManagementObject obj in sizeSearcher.Get())
            {
                string instanceName = obj["InstanceName"]?.ToString() ?? string.Empty;
                (string key, string edid) = ExtractKeyFromWmiInstanceName(instanceName);
                if (string.IsNullOrEmpty(key))
                {
                    continue;
                }

                double wCm = Convert.ToDouble(obj["MaxHorizontalImageSize"] ?? 0);
                double hCm = Convert.ToDouble(obj["MaxVerticalImageSize"] ?? 0);
                friendlyNames.TryGetValue(key, out string? friendly);

                map[key] = new WmiDisplayMetadata(key, edid, wCm, hCm, friendly ?? edid);
            }
        }
        catch
        {
            // Fall back to 96-DPI estimate if WMI size query fails.
        }

        return map;
    }

    private static string DecodeUShortString(ushort[]? codes)
    {
        if (codes is null || codes.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(codes.Length);
        foreach (ushort code in codes)
        {
            if (code == 0)
            {
                break;
            }
            sb.Append((char)code);
        }

        return sb.ToString().Trim();
    }

    [GeneratedRegex(@"_\d+$")]
    private static partial Regex TrailingWmiSuffixRegex();
}
