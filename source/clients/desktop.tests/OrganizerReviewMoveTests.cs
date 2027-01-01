using Xunit;

namespace Cercano.Desktop.Tests;

/// <summary>Moving whole suggested groups, and existing projects with nothing suggested. Pure state, synthetic data.</summary>
public sealed class OrganizerReviewMoveTests
{
    private static readonly ProjectState State = new(3, [new("p1", "Docs", "", 9), new("p2", "Ops", "", 0), new("p3", "Later", "", 2)],
        new Dictionary<string, string>(), null);
    private static readonly ChatSummary[] History = [.. new[] { "a", "b", "c", "d" }.Select(id => new ChatSummary(id, id, "/work", "", DateTimeOffset.UnixEpoch))];

    // The agent gave references for Docs and Ops, but not for Later.
    private static OrganizerReview Bound(bool matchExisting = true) => OrganizerReview.From(
        new(3, matchExisting ? [new("p1", ["a"])] : [], [new("Beta", ["b", "c"])], matchExisting ? ["d"] : ["a", "d"], false,
            new OrganizerApplyBinding("or_1", 3, DateTimeOffset.MaxValue, History.ToDictionary(c => c.Id, c => "ref-" + c.Id),
                new Dictionary<string, string> { ["p1"] = "r1", ["p2"] = "r2" }, new Dictionary<string, OrganizerCandidateInfo>())),
        new(MatchExisting: matchExisting), State, History)!;

    [Fact]
    public void ProjectsWithoutSuggestionsNeverReachGroupsCountsOrApply()
    {
        var review = Bound();
        Assert.Equal(["Later", "Ops"], review.ProjectsWithoutSuggestions.Select(p => p.Name));
        Assert.Equal(["Docs"], review.ExistingGroups.Select(g => g.Name));
        Assert.Equal(["Docs", "Beta"], review.Summarize().Destinations.Select(d => d.Name));
        Assert.DoesNotContain(review.ToApplyRequest()!.Assignments, a => a.ProjectRef == "r2");
    }

    [Fact]
    public void MovingAGroupToAnEmptyProjectAppliesItsReferenceAndCreatesNothing()
    {
        var review = Bound();
        var beta = review.NewGroups.Single().Key;
        var to = review.GroupDestinations(beta);
        Assert.Equal(["Docs", "Ops"], to.Select(d => d.Label)); // not Beta itself, nor Later without a reference
        var ops = review.MoveAll(beta, to[1])!;
        Assert.Equal("p2", ops.ProjectId);
        Assert.Equal(["b", "c"], ops.Chats);
        var request = review.ToApplyRequest()!;
        Assert.Empty(request.NewProjects);
        Assert.Equal(["ref-a>r1", "ref-b>r2", "ref-c>r2"], request.Assignments.Select(a => $"{a.ChatRef}>{a.ProjectRef}").Order());
        Assert.Equal(["Docs"], review.GroupDestinations(ops.Key).Select(d => d.Label));
        // Moving on again leaves no empty group behind.
        Assert.Equal(["a", "b", "c"], review.MoveAll(ops.Key, review.GroupDestinations(ops.Key).Single())!.Chats);
        Assert.Contains("Ops", review.ProjectsWithoutSuggestions.Select(p => p.Name));
    }

    [Fact]
    public void MovingBetweenExcludedGroupsDoesNotIncludeThem()
    {
        var review = Bound();
        var beta = review.NewGroups.Single().Key;
        review.SetIncluded(beta, false);
        review.SetIncluded("existing:p1", false);
        Assert.False(review.MoveAll(beta, review.GroupDestinations(beta)[0])!.Included);
        Assert.Equal(0, review.Summarize().ChatsToMove);
    }

    [Fact]
    public void MovingAnExcludedGroupToAnEmptyProjectKeepsItExcluded()
    {
        var review = Bound();
        var beta = review.NewGroups.Single().Key;
        review.SetIncluded(beta, false);
        Assert.False(review.MoveAll(beta, review.GroupDestinations(beta)[1])!.Included);
        Assert.Equal(1, review.Summarize().ChatsToMove);
    }

    [Fact]
    public void UnavailableOrRepeatedTargetsChangeNothing()
    {
        var review = Bound();
        var beta = review.NewGroups.Single().Key;
        foreach (var to in new OrganizerDestination[]
                 {
                     new("Later", null, "p3", OrganizerPlace.ExistingProject), new("Gone", null, "p9", OrganizerPlace.ExistingProject),
                     new("Beta", beta, null, OrganizerPlace.Group), new("Needs review", null, null, OrganizerPlace.NeedsReview),
                 })
            Assert.Null(review.MoveAll(beta, to));
        Assert.Null(review.MoveAll("existing:p1", new("Docs", null, "p1", OrganizerPlace.ExistingProject)));
        Assert.False(review.Move("a", new("Docs", null, "p1", OrganizerPlace.ExistingProject)));
        Assert.Equal(["existing:p1", beta], review.Groups.Select(g => g.Key));
        Assert.Equal(["b", "c"], review.Group(beta)!.Chats);
    }

    [Fact]
    public void MatchExistingOffMakesEveryExistingProjectUnavailable()
    {
        var review = Bound(matchExisting: false);
        Assert.Equal(3, review.ProjectsWithoutSuggestions.Count());
        Assert.Empty(review.GroupDestinations(review.NewGroups.Single().Key));
        Assert.DoesNotContain(review.Destinations("d"), d => d.ProjectId != null);
        Assert.Equal("A project named “Ops” already exists. Choose another name.", review.NewNameProblem("Ops"));
    }
}
