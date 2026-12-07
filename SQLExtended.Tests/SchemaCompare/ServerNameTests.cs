using System;
using SQLExtended.SchemaCompare.UI;
using Xunit;

namespace SQLExtended.Tests.SchemaCompare;

/// <summary>
/// Every way SQL Server spells the local instance is one server, and an instance suffix stays with it. The hosts
/// canonicalise with this before they store or look up a connection, so <c>.</c> and the name SSMS harvested meet.
/// </summary>
public class ServerNameTests
{
    [Theory]
    [InlineData(".")]
    [InlineData("(local)")]
    [InlineData("(LOCAL)")]
    [InlineData("local")]
    [InlineData("Local")]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    [InlineData(" . ")]
    public void A_local_alias_is_the_machine_name(string alias)
        => Assert.Equal(Environment.MachineName, ServerName.Canonicalize(alias), ignoreCase: true);

    [Theory]
    [InlineData(".\\SQLEXPRESS")]
    [InlineData("(local)\\SQLEXPRESS")]
    [InlineData("(LOCAL)\\SQLEXPRESS")]
    [InlineData("local\\SQLEXPRESS")]
    [InlineData("localhost\\SQLEXPRESS")]
    [InlineData("localhost\\sqlexpress")]
    public void A_local_alias_keeps_its_instance(string alias)
        => Assert.Equal(Environment.MachineName + "\\SQLEXPRESS", ServerName.Canonicalize(alias), ignoreCase: true);

    [Theory]
    [InlineData("SERVER\\INST")]
    [InlineData("server\\inst")]
    [InlineData("GENGER-SQL")]
    public void A_real_server_is_unchanged(string server)
        => Assert.Equal(server, ServerName.Canonicalize(server));

    [Theory]
    [InlineData(".")]
    [InlineData("local")]
    [InlineData("(local)")]
    [InlineData("localhost")]
    [InlineData("LOCALHOST\\SQLEXPRESS")]
    public void IsLocal_recognises_every_alias(string server)
        => Assert.True(ServerName.IsLocal(server));

    [Fact]
    public void IsLocal_is_false_for_another_server()
        => Assert.False(ServerName.IsLocal("some-other-server\\INST"));

    [Fact]
    public void Same_matches_aliases_and_ignores_case()
    {
        Assert.True(ServerName.Same(".", Environment.MachineName));
        Assert.True(ServerName.Same("(local)", "localhost"));
        Assert.True(ServerName.Same(".\\SQLEXPRESS", "localhost\\sqlexpress"));
        Assert.True(ServerName.Same("SERVER\\INST", "server\\inst"));
    }

    [Fact]
    public void Same_separates_different_servers_and_instances()
    {
        Assert.False(ServerName.Same("SERVER\\INST", "SERVER\\OTHER"));
        Assert.False(ServerName.Same("SERVER-A", "SERVER-B"));
    }

    [Fact]
    public void Canonicalize_trims_and_keeps_null_and_empty()
    {
        Assert.Equal("SERVER\\INST", ServerName.Canonicalize("  SERVER\\INST  "));
        Assert.Equal("", ServerName.Canonicalize(""));
        Assert.Equal("", ServerName.Canonicalize(null));
    }
}