using OpenModulePlatform.Portal.Models;
using OpenModulePlatform.Portal.Pages.Admin;

namespace OpenModulePlatform.Portal.Tests.Pages;

public sealed class PortalEntriesLayoutOrderTests
{
    [Fact]
    public void Siblings_AreOrderedBySortOrderThenName()
    {
        var ordered = Order(
            Row(1, null, "Alpha", 30),
            Row(2, null, "zulu", 10),
            Row(3, null, "Bravo", 20),
            Row(4, null, "alpine", 20));

        Assert.Equal(new[] { 2, 4, 3, 1 }, ordered);
    }

    [Fact]
    public void Children_FollowTheirParentDirectly()
    {
        var ordered = Order(
            Row(1, null, "First", 10),
            Row(2, null, "Second", 20),
            Row(3, 2, "Second child B", 20),
            Row(4, 1, "First child", 90),
            Row(5, 2, "Second child A", 10),
            Row(6, 5, "Grandchild", 5));

        Assert.Equal(new[] { 1, 4, 2, 5, 6, 3 }, ordered);
    }

    [Fact]
    public void RowWithMissingParent_IsOrderedAsTopLevel()
    {
        var ordered = Order(
            Row(1, null, "First", 10),
            Row(2, 99, "Orphan", 20),
            Row(3, null, "Last", 30));

        Assert.Equal(new[] { 1, 2, 3 }, ordered);
    }

    [Fact]
    public void ParentCycle_KeepsEveryRowOnce()
    {
        var ordered = Order(
            Row(1, 2, "Cycle A", 10),
            Row(2, 1, "Cycle B", 20),
            Row(3, 3, "Own parent", 30),
            Row(4, null, "Top level", 40));

        Assert.Equal(new[] { 4, 1, 2, 3 }, ordered);
    }

    private static int[] Order(params PortalEntryAdminRow[] rows)
        => PortalEntriesModel.OrderByStoredLayout(rows).Select(row => row.PortalEntryId).ToArray();

    private static PortalEntryAdminRow Row(int id, int? parentId, string name, int sortOrder)
        => new()
        {
            PortalEntryId = id,
            ParentEntryId = parentId,
            EntryKey = $"entry-{id}",
            DisplayName = name,
            DefaultSortOrder = sortOrder
        };
}
