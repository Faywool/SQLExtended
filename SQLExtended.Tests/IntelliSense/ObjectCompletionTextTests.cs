using SQLExtended.IntelliSense;
using Xunit;

namespace SQLExtended.Tests.IntelliSense;

/// <summary>
/// The schema half of a cross-database completion name. The bug these pin: with the cursor after
/// <c>SELECT * FROM PSREF_PCG_WindChill.</c> the list displayed <c>dbo.BS_ProductList</c> but inserted
/// <c>BS_ProductList</c>. A bare name there resolves to that database's default schema, which is <c>dbo</c> on
/// most instances and need not be, so writing the schema out is what makes the insert mean what the display says.
/// </summary>
public class ObjectCompletionTextTests
{
    [Fact]
    public void DatabaseQualifier_InsertsTheSchemaOfADboObject()
    {
        Assert.Equal("dbo.BS_ProductList", ObjectCompletionText.InsertText("dbo", "BS_ProductList", includeSchema: true));
    }

    [Fact]
    public void DatabaseQualifier_CommitsTheSchemaIntoTheWholeName()
    {
        // The replacement span starts after the typed dot, so this is the text that lands in the editor.
        const string before = "SELECT * FROM PSREF_PCG_WindChill.";
        Assert.Equal(
            "SELECT * FROM PSREF_PCG_WindChill.dbo.BS_ProductList",
            before + ObjectCompletionText.InsertText("dbo", "BS_ProductList", includeSchema: true));
    }

    [Fact]
    public void DatabaseQualifier_FilterTextStillCarriesTheSchema()
    {
        Assert.Equal("dbo.BS_ProductList BS_ProductList", ObjectCompletionText.FilterText("dbo.BS_ProductList", "BS_ProductList"));
    }

    [Fact]
    public void DatabaseQualifier_QualifiesANonDboSchemaToo()
    {
        Assert.Equal("Final.BS_ProductList", ObjectCompletionText.InsertText("Final", "BS_ProductList", includeSchema: true));
    }

    [Fact]
    public void TypedSchema_InsertsOnlyTheObjectName()
    {
        // OtherDb.dbo. already has the schema in the editor; repeating it would produce OtherDb.dbo.dbo.T.
        Assert.Equal("BS_ProductList", ObjectCompletionText.InsertText("dbo", "BS_ProductList", includeSchema: false));
    }

    [Fact]
    public void QuotingAppliesToBothSegments()
    {
        Assert.Equal("[My Schema].[Order Lines]", ObjectCompletionText.InsertText("My Schema", "Order Lines", includeSchema: true));
    }

    [Fact]
    public void LinkedObjectWithoutASchema_IsInsertedBare()
    {
        Assert.Equal("Orders", ObjectCompletionText.InsertText(null, "Orders", includeSchema: true));
    }
}