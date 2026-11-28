using SpanWall.Models;

namespace SpanWall.Services;

public enum PauseReason
{
    None,
    ManualPause,
    FullscreenApp,
    WorkstationLocked,
    OnBattery,
    SystemSuspended,
    Disabled,
    EmptyPool
}

/// <summary>
/// Manages wallpaper playlist ordering, non-repeating SmartShuffle bag, navigation history, and timer state.
/// </summary>
public sealed class RotationEngine
{
    private readonly Random _random;
    private readonly List<WallpaperItem> _pool = new();
    private readonly Queue<string> _shuffleBag = new();
    private readonly List<IReadOnlyList<string>> _history = new();
    private int _historyIndex = -1;
    private int _sequentialCursor = -1;
    private SortOrder _currentSortOrder = SortOrder.SmartShuffle;

    public RotationEngine(Random? random = null)
    {
        _random = random ?? Random.Shared;
    }

    public int EligibleCount => _pool.Count;
    public bool CanGoPrevious => _historyIndex > 0;
    public IReadOnlyList<string> CurrentSelection =>
        _historyIndex >= 0 && _historyIndex < _history.Count
            ? _history[_historyIndex]
            : Array.Empty<string>();

    public void UpdateLibrary(
        IReadOnlyList<WallpaperItem> allItems,
        SortOrder sortOrder,
        bool favoritesOnly,
        IReadOnlySet<string> excludedPaths,
        IReadOnlySet<string> favoritePaths)
    {
        IEnumerable<WallpaperItem> filtered = allItems
            .Where(item => !excludedPaths.Contains(item.FilePath))
            .Where(item => !favoritesOnly || favoritePaths.Contains(item.FilePath));

        List<WallpaperItem> ordered = sortOrder switch
        {
            SortOrder.NameAscending => filtered.OrderBy(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList(),
            SortOrder.DateNewestFirst => filtered.OrderByDescending(i => i.LastWriteUtc).ThenBy(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList(),
            SortOrder.DateOldestFirst => filtered.OrderBy(i => i.LastWriteUtc).ThenBy(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList(),
            _ => filtered.ToList()
        };

        bool orderChanged = _currentSortOrder != sortOrder;
        _currentSortOrder = sortOrder;

        _pool.Clear();
        _pool.AddRange(ordered);

        // Keep shuffle bag valid by pruning items no longer in the eligible pool.
        var validPaths = new HashSet<string>(_pool.Select(p => p.FilePath), StringComparer.OrdinalIgnoreCase);
        var retained = _shuffleBag.Where(p => validPaths.Contains(p)).ToList();
        _shuffleBag.Clear();
        foreach (string p in retained)
        {
            _shuffleBag.Enqueue(p);
        }

        if (orderChanged)
        {
            _sequentialCursor = -1;
        }
        else if (_sequentialCursor >= _pool.Count)
        {
            _sequentialCursor = _pool.Count - 1;
        }
    }

    public IReadOnlyList<string> Next(int desiredCount = 1)
    {
        if (_historyIndex >= 0 && _historyIndex < _history.Count - 1)
        {
            _historyIndex++;
            return _history[_historyIndex];
        }

        if (_pool.Count == 0)
        {
            return Array.Empty<string>();
        }

        int take = Math.Clamp(desiredCount, 1, _pool.Count);
        var picked = new List<string>(take);
        var usedThisTurn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < take; i++)
        {
            string? next = _currentSortOrder == SortOrder.SmartShuffle
                ? PopNextShufflePath(usedThisTurn)
                : PopNextSequentialPath();

            if (next is not null)
            {
                picked.Add(next);
                usedThisTurn.Add(next);
            }
        }

        if (picked.Count == 0)
        {
            return Array.Empty<string>();
        }

        RecordHistory(picked);
        return picked;
    }

    public IReadOnlyList<string> Previous()
    {
        if (!CanGoPrevious)
        {
            return CurrentSelection;
        }

        _historyIndex--;
        return _history[_historyIndex];
    }

    public IReadOnlyList<string> SelectExplicit(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return Array.Empty<string>();
        }

        List<string> copy = paths.ToList();
        RecordHistory(copy);
        return copy;
    }

    public void SeedInitialSelection(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || _history.Count > 0)
        {
            return;
        }
        _history.Add(paths.ToList());
        _historyIndex = 0;
    }

    public static PauseReason EvaluatePauseReason(
        AppSettings settings,
        int eligibleCount,
        bool isManualPaused,
        bool isFullscreenActive,
        bool isSessionLocked,
        bool isOnBattery,
        bool isSuspended)
    {
        if (!settings.RotationEnabled) return PauseReason.Disabled;
        if (eligibleCount == 0) return PauseReason.EmptyPool;
        if (isManualPaused) return PauseReason.ManualPause;
        if (isSuspended) return PauseReason.SystemSuspended;
        if (settings.PauseWhenLocked && isSessionLocked) return PauseReason.WorkstationLocked;
        if (settings.PauseWhenFullscreen && isFullscreenActive) return PauseReason.FullscreenApp;
        if (settings.PauseOnBattery && isOnBattery) return PauseReason.OnBattery;
        return PauseReason.None;
    }

    private string? PopNextShufflePath(HashSet<string> avoidInBatch)
    {
        if (_pool.Count == 0)
        {
            return null;
        }

        if (_shuffleBag.Count == 0)
        {
            RefillShuffleBag();
        }

        // Prevent duplicating an image within the same multi-monitor turn if possible.
        int attempts = _shuffleBag.Count;
        while (attempts-- > 0 && _shuffleBag.Count > 0)
        {
            string candidate = _shuffleBag.Dequeue();
            if (!avoidInBatch.Contains(candidate))
            {
                return candidate;
            }
            _shuffleBag.Enqueue(candidate);
        }

        return _shuffleBag.Count > 0 ? _shuffleBag.Dequeue() : _pool[0].FilePath;
    }

    private void RefillShuffleBag()
    {
        List<string> items = _pool.Select(p => p.FilePath).ToList();
        for (int i = items.Count - 1; i > 0; i--)
        {
            int j = _random.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }

        // Avoid repeating the very last active image first on bag rollover when multiple images exist.
        string? lastActive = CurrentSelection.FirstOrDefault();
        if (items.Count > 1 && lastActive is not null && items[0].Equals(lastActive, StringComparison.OrdinalIgnoreCase))
        {
            (items[0], items[^1]) = (items[^1], items[0]);
        }

        _shuffleBag.Clear();
        foreach (string item in items)
        {
            _shuffleBag.Enqueue(item);
        }
    }

    private string? PopNextSequentialPath()
    {
        if (_pool.Count == 0)
        {
            return null;
        }

        _sequentialCursor = (_sequentialCursor + 1) % _pool.Count;
        return _pool[_sequentialCursor].FilePath;
    }

    private void RecordHistory(IReadOnlyList<string> selection)
    {
        if (_historyIndex < _history.Count - 1)
        {
            _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
        }

        _history.Add(selection);
        _historyIndex = _history.Count - 1;

        const int maxHistory = 100;
        if (_history.Count > maxHistory)
        {
            int removeCount = _history.Count - maxHistory;
            _history.RemoveRange(0, removeCount);
            _historyIndex -= removeCount;
        }
    }
}
