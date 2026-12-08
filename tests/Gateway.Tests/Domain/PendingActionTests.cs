using Gateway.Domain;

namespace Gateway.Tests.Domain;

public class PendingActionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
    private static readonly Caller Lien = new("lien", "Lien", new HashSet<string> { Roles.CasesRead, Roles.CasesProposeWrite });
    private static readonly Caller Marc = new("marc", "Marc", new HashSet<string> { Roles.CasesRead, Roles.CasesProposeWrite });

    private static PendingAction NewAction() => PendingAction.Create(
        Guid.NewGuid(), Lien,
        new WriteProposal(new CrmId("d365", "1"), WriteKind.Note, "Part ordered.", null, null),
        new Case("d365:1", "d365:9", "CAS-01042", "Fan motor", "In progress", "High", "Breakdown", Now, new Untrusted("")),
        new Customer("d365:9", "Jan Janssens", "Gent", null, null, false, "d365"),
        Now);

    [Fact]
    public void A_new_action_is_pending_for_24_hours()
    {
        var a = NewAction();
        Assert.Equal(PendingStatus.Pending, a.Status);
        Assert.Equal(Now.AddHours(24), a.ExpiresAt);
        Assert.Equal("CAS-01042", a.CaseNumber);
        Assert.Null(a.CannotDecide(Lien, Now.AddHours(23)));
    }

    [Fact]
    public void Only_the_proposer_can_decide() => Assert.NotNull(NewAction().CannotDecide(Marc, Now));

    [Fact]
    public void Proposer_without_write_role_cannot_decide()
    {
        var reader = Lien with { Roles = new HashSet<string> { Roles.CasesRead } };
        Assert.NotNull(NewAction().CannotDecide(reader, Now));
    }

    [Fact]
    public void After_24_hours_it_cannot_be_approved()
    {
        var a = NewAction();
        Assert.True(a.IsExpired(Now.AddHours(24)));
        Assert.Equal("This action has expired.", a.CannotDecide(Lien, Now.AddHours(24)));
    }

    [Fact]
    public void Decisions_are_final()
    {
        var a = NewAction();
        Assert.Throws<InvalidOperationException>(() => a.MarkExecuted("rec-1", null, Now)); // not approved yet
        a.Approve(Now);
        Assert.Equal("This action is already approved.", a.CannotDecide(Lien, Now));
        a.MarkExecuted("rec-1", "https://crm.example/rec-1", Now);
        Assert.Equal(PendingStatus.Executed, a.Status);
        Assert.Equal("This action is already executed.", a.CannotDecide(Lien, Now));
        Assert.Throws<InvalidOperationException>(() => a.Reject(Now));
    }

    [Fact]
    public void Rejected_and_failed_are_terminal()
    {
        var r = NewAction();
        r.Reject(Now);
        Assert.Throws<InvalidOperationException>(() => r.MarkExecuted("x", null, Now));

        var f = NewAction();
        f.Approve(Now);
        f.MarkFailed("CRM unavailable", Now);
        Assert.Equal("CRM unavailable", f.Error);
        Assert.Throws<InvalidOperationException>(() => f.MarkExpired(Now));
    }

    [Fact]
    public void A_claim_can_be_released_when_the_approver_must_sign_in_again()
    {
        var a = NewAction();
        Assert.Throws<InvalidOperationException>(() => a.Release()); // only an approved claim
        a.Approve(Now);
        a.Release();
        Assert.Equal(PendingStatus.Pending, a.Status);
        Assert.Null(a.DecidedAt);
        Assert.Null(a.CannotDecide(Lien, Now)); // can be approved again
    }
}
