using Gateway.Crm;
using Gateway.Data;
using Gateway.Domain;
using Gateway.PendingActions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gateway.Tests.Integration;

/// <summary>
/// After a gateway restart the in-memory token cache is empty, so writing to Dataverse as the approver
/// needs a fresh sign-in. The action must stay pending, not fail, and approving again must work.
/// </summary>
[Collection("gateway")]
public sealed class SignInAgainTests(GatewayFixture f)
{
    private static readonly Caller Lien = new("lien.peeters", "Lien", new HashSet<string> { Roles.CasesRead, Roles.CasesProposeWrite });

    /// <summary>Behaves like Dataverse with an empty token cache on the first write, and normally after that.</summary>
    private sealed class CacheLostCrm : ICrmAdapter
    {
        public int Writes { get; private set; }
        private bool _signedIn;
        public string Prefix => "d365";
        public void SignIn() => _signedIn = true;
        public Task<IReadOnlyList<Customer>> FindCustomersAsync(string q, int max, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<Case>?> ListOpenCasesAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<CaseDetail?> GetCaseAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<CrmRecord> AddTaskAsync(string c, string s, DateOnly d, Guid a, CancellationToken ct) => throw new NotSupportedException();
        public Task<CrmRecord> AddNoteAsync(string caseId, string text, Guid actionId, CancellationToken ct)
        {
            // The real chain: MSAL → SignInRequiredException → wrapped by the Dataverse client and adapter.
            if (!_signedIn) throw new CrmUnavailableException("d365", new InvalidOperationException("005", new SignInRequiredException(new Exception("No account or login hint"))));
            Writes++;
            return Task.FromResult(new CrmRecord(actionId.ToString(), null));
        }
    }

    [Fact]
    public async Task A_lost_token_cache_keeps_the_action_pending_until_the_approver_signs_in_again()
    {
        var crm = new CacheLostCrm();
        await using var scope = f.Factory.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<GatewayDb>();
        var service = new PendingActionService(db, new CrmRouter([crm]), sp.GetRequiredService<AuditLog>(), f.Clock,
            sp.GetRequiredService<IConfiguration>(), NullLogger<PendingActionService>.Instance);

        var action = PendingAction.Create(Guid.NewGuid(), Lien,
            new WriteProposal(new CrmId("d365", "case-1"), WriteKind.Note, "Part ordered.", null, null),
            new Case("d365:case-1", "d365:c", "CAS-09999", "Test", "New", "Normal", "Breakdown", f.Clock.GetUtcNow(), new Untrusted("")),
            new Customer("d365:c", "Test Customer", "Gent", null, null, false, "d365"), f.Clock.GetUtcNow());
        db.PendingActions.Add(action);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PendingActionService.SignInAgain, await service.ApproveAsync(action.Id, Lien, TestContext.Current.CancellationToken));
        await db.Entry(action).ReloadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(PendingStatus.Pending, action.Status);
        Assert.Equal(0, crm.Writes);

        crm.SignIn();
        Assert.Null(await service.ApproveAsync(action.Id, Lien, TestContext.Current.CancellationToken));
        Assert.Equal(PendingStatus.Executed, (await db.PendingActions.AsNoTracking().SingleAsync(a => a.Id == action.Id, TestContext.Current.CancellationToken)).Status);
        Assert.Equal(1, crm.Writes);
        Assert.Contains(await db.Audit.Where(a => a.Tool == "approve_action").Select(a => a.Decision).ToListAsync(TestContext.Current.CancellationToken),
            d => d == "error: sign_in_required");
    }
}
