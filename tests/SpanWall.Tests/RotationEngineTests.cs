using SpanWall.Models;
using SpanWall.Services;
using Xunit;

namespace SpanWall.Tests;

public sealed class RotationEngineTests
{
    private static List<WallpaperItem> MakeItems(int count) =>
        Enumerable.Range(1, count)
            .Select(i => new WallpaperItem
            {
                FilePath = $@"C:\Walls\img_{i:D2}.jpg",
                Width = 3840,
                Height = 1080,
                LastWriteUtc = new DateTime(2026, 1, i, 0, 0, 0, DateTimeKind.Utc)
            })
            .ToList();

    [Fact]
    public void SmartShuffle_VisitsEveryItemOnceBeforeRepeating()
    {
        var engine = new RotationEngine(new Random(42));
        List<WallpaperItem> items = MakeItems(6);

        engine.UpdateLibrary(
            items,
            SortOrder.SmartShuffle,
            favoritesOnly: false,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 6; i++)
        {
            IReadOnlyList<string> pick = engine.Next(1);
            Assert.Single(pick);
            Assert.True(seen.Add(pick[0]), $"Duplicate item {pick[0]} within first full shuffle cycle");
        }

        Assert.Equal(6, seen.Count);
    }

    [Fact]
    public void UpdateLibrary_RespectsExcludedAndFavoritesOnly()
    {
        var engine = new RotationEngine(new Random(1));
        List<WallpaperItem> items = MakeItems(5);

        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { items[0].FilePath };
        var favorites = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { items[0].FilePath, items[2].FilePath, items[4].FilePath };

        engine.UpdateLibrary(items, SortOrder.NameAscending, favoritesOnly: true, excluded, favorites);

        Assert.Equal(2, engine.EligibleCount);
        Assert.Equal(items[2].FilePath, engine.Next(1)[0]);
        Assert.Equal(items[4].FilePath, engine.Next(1)[0]);
    }

    [Fact]
    public void PreviousAndNext_NavigateHistoryAccurately()
    {
        var engine = new RotationEngine(new Random(7));
        List<WallpaperItem> items = MakeItems(4);
        engine.UpdateLibrary(
            items,
            SortOrder.NameAscending,
            favoritesOnly: false,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        string first = engine.Next(1)[0];
        string second = engine.Next(1)[0];
        string third = engine.Next(1)[0];

        Assert.True(engine.CanGoPrevious);
        Assert.Equal(second, engine.Previous()[0]);
        Assert.Equal(first, engine.Previous()[0]);
        Assert.False(engine.CanGoPrevious);

        Assert.Equal(second, engine.Next(1)[0]);
        Assert.Equal(third, engine.Next(1)[0]);
    }

    [Fact]
    public void NextBatch_PerMonitorIndependent_PicksDistinctImages()
    {
        var engine = new RotationEngine(new Random(99));
        List<WallpaperItem> items = MakeItems(4);
        engine.UpdateLibrary(
            items,
            SortOrder.SmartShuffle,
            favoritesOnly: false,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        IReadOnlyList<string> pair = engine.Next(2);
        Assert.Equal(2, pair.Count);
        Assert.NotEqual(pair[0], pair[1]);
    }

    [Fact]
    public void EvaluatePauseReason_RespectsPriorityGuards()
    {
        var settings = new AppSettings
        {
            RotationEnabled = true,
            PauseWhenFullscreen = true,
            PauseWhenLocked = true,
            PauseOnBattery = true
        };

        Assert.Equal(PauseReason.FullscreenApp, RotationEngine.EvaluatePauseReason(settings, 5, false, true, false, false, false));
        Assert.Equal(PauseReason.WorkstationLocked, RotationEngine.EvaluatePauseReason(settings, 5, false, false, true, false, false));
        Assert.Equal(PauseReason.OnBattery, RotationEngine.EvaluatePauseReason(settings, 5, false, false, false, true, false));
        Assert.Equal(PauseReason.ManualPause, RotationEngine.EvaluatePauseReason(settings, 5, true, false, false, false, false));
        Assert.Equal(PauseReason.None, RotationEngine.EvaluatePauseReason(settings, 5, false, false, false, false, false));
    }
}
