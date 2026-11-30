using System.IO;

namespace SpanWall.Services;

/// <summary>
/// Pure helper methods for multi-monitor wallpaper slot assignment, swapping, and tile badges.
/// </summary>
public static class MonitorSelectionHelper
{
    public static List<string> BuildPerMonitorSelection(
        IReadOnlyList<string> currentPaths,
        string chosenPath,
        int targetMonitorIndex,
        int monitorCount,
        IEnumerable<string> eligibleFallbackPaths,
        Func<string, bool>? pathExists = null)
    {
        int count = Math.Max(1, monitorCount);
        if (count == 1)
        {
            return new List<string> { chosenPath };
        }

        int target = Math.Clamp(targetMonitorIndex, 0, count - 1);
        Func<string, bool> exists = pathExists ?? File.Exists;

        var result = new string?[count];
        result[target] = chosenPath;

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { chosenPath };

        // Preserve existing valid wallpapers on all non-target monitors.
        for (int i = 0; i < count; i++)
        {
            if (i == target)
            {
                continue;
            }

            if (i < currentPaths.Count)
            {
                string candidate = currentPaths[i];
                if (!string.IsNullOrWhiteSpace(candidate) && exists(candidate))
                {
                    result[i] = candidate;
                    used.Add(candidate);
                }
            }
        }

        List<string> fallbacks = eligibleFallbackPaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Fill any missing slots with unused eligible wallpapers before falling back to chosenPath.
        for (int i = 0; i < count; i++)
        {
            if (result[i] is not null)
            {
                continue;
            }

            string? pick = fallbacks.FirstOrDefault(p => !used.Contains(p))
                ?? fallbacks.FirstOrDefault(p => !p.Equals(chosenPath, StringComparison.OrdinalIgnoreCase))
                ?? chosenPath;

            result[i] = pick;
            used.Add(pick);
        }

        return result.Select(p => p!).ToList();
    }

    public static List<string> BuildAllMonitorsSelection(string chosenPath, int monitorCount)
    {
        int count = Math.Max(1, monitorCount);
        return Enumerable.Repeat(chosenPath, count).ToList();
    }

    public static List<string> SwapMonitors(IReadOnlyList<string> currentPaths, int monitorCount)
    {
        int count = Math.Max(1, monitorCount);
        if (count < 2 || currentPaths.Count < 2)
        {
            return currentPaths.ToList();
        }

        var padded = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            padded.Add(currentPaths[i % currentPaths.Count]);
        }

        var swapped = new List<string>(count);
        for (int i = 1; i < count; i++)
        {
            swapped.Add(padded[i]);
        }
        swapped.Add(padded[0]);
        return swapped;
    }

    public static string FormatActiveMonitorBadge(
        string tilePath,
        IReadOnlyList<string> activePaths,
        int monitorCount,
        bool isPerMonitorMode)
    {
        if (string.IsNullOrWhiteSpace(tilePath) || activePaths.Count == 0)
        {
            return string.Empty;
        }

        if (!isPerMonitorMode || monitorCount <= 1)
        {
            return activePaths.Any(p => string.Equals(p, tilePath, StringComparison.OrdinalIgnoreCase))
                ? "ACTIVE"
                : string.Empty;
        }

        var indices = new List<int>();
        for (int i = 0; i < monitorCount; i++)
        {
            string assigned = activePaths[i % activePaths.Count];
            if (string.Equals(assigned, tilePath, StringComparison.OrdinalIgnoreCase))
            {
                indices.Add(i + 1);
            }
        }

        if (indices.Count == 0)
        {
            return string.Empty;
        }

        return "DISPLAY " + string.Join(" & ", indices);
    }
}
