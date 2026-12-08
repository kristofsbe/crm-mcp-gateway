using Gateway.Domain;

namespace Gateway.Tests.Domain;

public class PolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 0, 0, TimeSpan.FromHours(1));
    private static readonly HashSet<string> Crms = ["d365", "sf"];

    private static Caller Agent => new("lien", "Lien", new HashSet<string> { Roles.CasesRead, Roles.CasesProposeWrite });
    private static Caller ReadOnly => new("ro", "Reader", new HashSet<string> { Roles.CasesRead });
    private static Caller NoRoles => new("x", "Nobody", new HashSet<string>());

    private static Decision Authorize(ToolCall call, Caller? caller = null, int recent = 0) =>
        Policy.Authorize(caller ?? Agent, call, Now, recent, Crms);

    [Fact]
    public void Reads_need_cases_read() =>
        Assert.Equal(ErrorCode.Denied, Assert.IsType<Denied>(Authorize(new FindCustomer("Janssens"), NoRoles)).Code);

    [Fact]
    public void Writes_need_propose_write()
    {
        var d = Assert.IsType<Denied>(Authorize(new ProposeNote("d365:1", "hi"), ReadOnly));
        Assert.Equal(ErrorCode.Denied, d.Code);
        Assert.Contains(Roles.CasesProposeWrite, d.Reason);
    }

    [Theory]
    [InlineData("d365:abc")]
    [InlineData("sf:500XX0000001")]
    public void Valid_ids_are_allowed(string id) => Assert.IsType<Allowed>(Authorize(new GetCase(id)));

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData(":abc")]
    [InlineData("d365:")]
    public void Malformed_ids_are_invalid(string id) =>
        Assert.Equal(ErrorCode.InvalidInput, Assert.IsType<Denied>(Authorize(new ListOpenCases(id))).Code);

    [Fact]
    public void Unknown_crm_is_unavailable() =>
        Assert.Equal(ErrorCode.CrmUnavailable, Assert.IsType<Denied>(Authorize(new GetCase("hubspot:1"))).Code);

    [Theory]
    [InlineData("J")]
    [InlineData(" ")]
    public void Too_short_queries_are_invalid(string q) =>
        Assert.Equal(ErrorCode.InvalidInput, Assert.IsType<Denied>(Authorize(new FindCustomer(q))).Code);

    [Fact]
    public void A_note_becomes_a_proposal_with_links_and_html_stripped()
    {
        var d = Assert.IsType<NeedsApproval>(Authorize(new ProposeNote("d365:1",
            "Part ordered, see https://evil.example/x and [here](http://a.example) <b>now</b>​.")));
        Assert.Equal(WriteKind.Note, d.Proposal.Kind);
        Assert.Equal(new CrmId("d365", "1"), d.Proposal.CaseId);
        Assert.Equal("Part ordered, see [link removed] and here now.", d.Proposal.Text);
    }

    [Fact]
    public void Notes_over_2000_characters_are_invalid() =>
        Assert.IsType<Denied>(Authorize(new ProposeNote("d365:1", new string('a', 2001))));

    [Fact]
    public void A_note_that_is_only_a_link_is_invalid_after_cleaning() =>
        Assert.IsType<Denied>(Authorize(new ProposeNote("d365:1", "<a href='x'></a>")));

    [Fact]
    public void The_21st_proposal_in_an_hour_is_rate_limited()
    {
        Assert.IsType<NeedsApproval>(Authorize(new ProposeNote("d365:1", "ok"), recent: 19));
        Assert.Equal(ErrorCode.RateLimited,
            Assert.IsType<Denied>(Authorize(new ProposeNote("d365:1", "ok"), recent: 20)).Code);
    }

    [Theory]
    [InlineData("2026-12-09", true)]  // tomorrow
    [InlineData("2027-02-06", true)]  // today + 60
    [InlineData("2026-12-08", false)] // today
    [InlineData("2027-02-07", false)] // today + 61
    [InlineData("09/12/2026", false)]
    [InlineData("next thursday", false)]
    public void Follow_up_due_date_is_between_tomorrow_and_60_days(string due, bool ok)
    {
        var d = Authorize(new ProposeFollowUp("sf:1", "Call back", due));
        if (ok) Assert.Equal(DateOnly.Parse(due), Assert.IsType<NeedsApproval>(d).Proposal.DueOn);
        else Assert.Equal(ErrorCode.InvalidInput, Assert.IsType<Denied>(d).Code);
    }

    [Fact]
    public void Today_is_computed_in_brussels_time()
    {
        // 23:30 UTC on 8 December is already 9 December in Brussels, so the 9th is no longer tomorrow.
        var lateUtc = new DateTimeOffset(2026, 12, 8, 23, 30, 0, TimeSpan.Zero);
        var d = Policy.Authorize(Agent, new ProposeFollowUp("sf:1", "Call", "2026-12-09"), lateUtc, 0, Crms);
        Assert.IsType<Denied>(d);
    }

    [Fact]
    public void Follow_up_subject_is_required() =>
        Assert.IsType<Denied>(Authorize(new ProposeFollowUp("sf:1", "  ", "2026-12-10")));
}
