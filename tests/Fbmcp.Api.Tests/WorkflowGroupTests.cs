// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.WorkflowGroups;

namespace Fbmcp.Api.Tests;

public class WorkflowGroupTests
{
    private static (List<WorkflowGroup> Groups, Dictionary<string, string[]> Errors) Run(params WorkflowGroup?[] groups)
    {
        var errors = new Dictionary<string, string[]>();
        return (WorkflowGroupService.Check(groups, errors), errors);
    }

    [Fact]
    public void A_named_group_of_two_workflows_is_valid_and_trimmed()
    {
        (List<WorkflowGroup> groups, Dictionary<string, string[]> errors) =
            Run(new WorkflowGroup("  Hardware errors ", ["xfs-dispense", "xfs-deposit", "xfs-dispense"]));
        Assert.Empty(errors);
        WorkflowGroup g = Assert.Single(groups);
        Assert.Equal("Hardware errors", g.Name);
        Assert.Equal(["xfs-dispense", "xfs-deposit"], g.Workflows);
    }

    [Fact]
    public void No_groups_is_valid()
    {
        Assert.Empty(Run().Errors);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a name that is far longer than forty chars")]
    public void A_name_takes_1_to_40_characters(string name)
    {
        Assert.Equal(["1-40 characters"], Run(new WorkflowGroup(name, ["a", "b"])).Errors["groups[0].name"]);
    }

    [Fact]
    public void Two_groups_may_not_share_a_name_ignoring_case()
    {
        Dictionary<string, string[]> errors = Run(new WorkflowGroup("Hardware", ["a", "b"]), new WorkflowGroup("hardware", ["c", "d"])).Errors;
        Assert.Equal(["used by another group"], errors["groups[1].name"]);
    }

    [Fact]
    public void A_group_holds_2_to_20_workflows()
    {
        Assert.Equal(["2-20 workflows"], Run(new WorkflowGroup("One", ["a", "a"])).Errors["groups[0].workflows"]);
        Assert.Equal(["2-20 workflows"], Run(new WorkflowGroup("Many", [.. Enumerable.Range(0, 21).Select(i => $"w{i}")])).Errors["groups[0].workflows"]);
    }

    [Fact]
    public void Workflow_ids_must_be_well_formed()
    {
        Assert.True(Run(new WorkflowGroup("Bad", ["ok", "Not OK"])).Errors.ContainsKey("groups[0].workflows"));
    }

    [Fact]
    public void A_missing_group_is_an_error()
    {
        Assert.True(Run((WorkflowGroup?)null).Errors.ContainsKey("groups[0]"));
    }

    [Fact]
    public void At_most_50_groups()
    {
        WorkflowGroup?[] many = [.. Enumerable.Range(0, 51).Select(i => new WorkflowGroup($"g{i}", ["a", "b"]))];
        Assert.Equal(["at most 50 groups"], Run(many).Errors["groups"]);
    }
}
