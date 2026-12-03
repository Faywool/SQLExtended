using System;
using SQLExtended.IntelliSense;
using Xunit;

namespace SQLExtended.Tests.IntelliSense;

/// <summary>
/// <see cref="CompletionUsageStore"/> is the only ranking signal that is about the user rather than the name,
/// and all three of its failure modes are silent: a store that leaks across databases promotes the wrong
/// <c>dbo.Orders</c>; one that never decays keeps a table used once last year at the top; one that keeps
/// growing turns every frequency into the same score.
/// </summary>
public class CompletionUsageStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    public CompletionUsageStoreTests() => CompletionUsageStore.Instance.Clear();

    [Fact]
    public void TheSameNameInTwoDatabasesIsTwoEntries()
    {
        var store = CompletionUsageStore.Instance;
        store.Record("SRV", "Sales", "dbo.Orders", Now);

        Assert.True(store.Score("SRV", "Sales", "dbo.Orders", Now) > 0);
        Assert.Equal(0, store.Score("SRV", "Warehouse", "dbo.Orders", Now));
        Assert.Equal(0, store.Score("OTHER", "Sales", "dbo.Orders", Now));
    }

    [Fact]
    public void AnUnknownObjectScoresNothing()
    {
        Assert.Equal(0, CompletionUsageStore.Instance.Score("SRV", "Sales", "dbo.Orders", Now));
        Assert.Equal(0, CompletionUsageStore.Instance.Score("SRV", "Sales", null, Now));
    }

    [Fact]
    public void RecencyDecaysToNothingOverTheWindow()
    {
        var store = CompletionUsageStore.Instance;
        store.Record("SRV", "Sales", "dbo.Orders", Now);

        int fresh = store.Score("SRV", "Sales", "dbo.Orders", Now);
        int later = store.Score("SRV", "Sales", "dbo.Orders", Now.AddDays(3.5));
        int stale = store.Score("SRV", "Sales", "dbo.Orders", Now.AddDays(30));

        Assert.True(fresh > later);
        Assert.True(later > stale);
        Assert.InRange(stale, 0, CompletionUsageStore.FrequencyWeight);
    }

    [Fact]
    public void FrequencyStopsCountingAtTheCap()
    {
        var store = CompletionUsageStore.Instance;
        for (int i = 0; i < CompletionUsageStore.FrequencyCapUses; i++)
            store.Record("SRV", "Sales", "dbo.Orders", Now);

        int atCap = store.Score("SRV", "Sales", "dbo.Orders", Now);

        for (int i = 0; i < 200; i++)
            store.Record("SRV", "Sales", "dbo.Orders", Now);

        Assert.Equal(atCap, store.Score("SRV", "Sales", "dbo.Orders", Now));
    }

    [Fact]
    public void TheScoreNeverExceedsTheContextBudget()
    {
        var store = CompletionUsageStore.Instance;
        for (int i = 0; i < 200; i++)
            store.Record("SRV", "Sales", "dbo.Orders", Now);

        Assert.InRange(store.Score("SRV", "Sales", "dbo.Orders", Now), 0,
            CompletionUsageStore.RecencyWeight + CompletionUsageStore.FrequencyWeight);
    }

    [Fact]
    public void PruneDropsEntriesOlderThanTheAgeLimit()
    {
        var store = CompletionUsageStore.Instance;
        store.Record("SRV", "Sales", "dbo.Orders", Now.AddDays(-40));
        store.Record("SRV", "Sales", "dbo.Customers", Now);

        store.Prune(Now, maxAgeDays: 30);

        Assert.Equal(0, store.Score("SRV", "Sales", "dbo.Orders", Now));
        Assert.True(store.Score("SRV", "Sales", "dbo.Customers", Now) > 0);
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public void PruneKeepsTheMostRecentlyUsedWhenOverTheEntryCap()
    {
        var store = CompletionUsageStore.Instance;
        store.Record("SRV", "Sales", "old", Now.AddDays(-2));
        for (int i = 0; i < 5; i++)
            store.Record("SRV", "Sales", $"recent{i}", Now);

        store.Prune(Now, maxAgeDays: 30, maxEntries: 2);

        Assert.Equal(2, store.Count);
        Assert.Equal(0, store.Score("SRV", "Sales", "old", Now));
    }

    [Fact]
    public void WhatIsWrittenCanBeReadBack()
    {
        var store = CompletionUsageStore.Instance;
        store.Record("SRV", "Sales", "dbo.Orders", Now);
        store.Record("SRV", "Sales", "dbo.Orders", Now);
        var lines = store.Serialize();

        store.Clear();
        store.Deserialize(lines);

        Assert.Equal(1, store.Count);
        Assert.True(store.Score("SRV", "Sales", "dbo.Orders", Now.AddMinutes(1)) > 0);
    }

    [Fact]
    public void ACorruptLineIsSkippedRatherThanFailingTheLoad()
    {
        var store = CompletionUsageStore.Instance;
        store.Deserialize(new[] { "SRV|Sales|dbo.Orders|not-a-number|2026-12-03T12:00:00Z", "garbage", string.Empty });

        Assert.Equal(0, store.Count);
    }
}