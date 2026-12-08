using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using Gateway.Domain;
using Gateway.PendingActions;
using Gateway.Tests.Integration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using Testcontainers.MsSql;

namespace Gateway.Tests.Live;

/// <summary>
/// Smoke test against the live Dataverse trial and Salesforce org, through the real MCP tools.
/// Opt-in: <c>LIVE_SMOKE=1 dotnet test -- --filter-class Gateway.Tests.Live.LiveSmokeTests</c>, with the shared
/// <c>~/.config/ai-demos/.env</c> (or <c>LIVE_ENV_FILE</c>). Reads as the app identity (no user sign-in), proposes and
/// approves one note and one follow-up per CRM, and reports per-tool latency (also written to
/// the temp folder as crm-mcp-gateway-live-smoke.txt). Writes synthetic notes only.
/// </summary>
public sealed class LiveSmokeTests
{
    private const string Agent = GatewayFixture.Agent;
    private static readonly Caller Lien = new("lien.peeters", "Lien", new HashSet<string> { Roles.CasesRead, Roles.CasesProposeWrite });

    [Fact]
    public async Task Every_tool_works_against_both_live_crms()
    {
        if (Environment.GetEnvironmentVariable("LIVE_SMOKE") != "1") Assert.Skip("Set LIVE_SMOKE=1 to run against the live CRMs.");
        var envFile = Environment.GetEnvironmentVariable("LIVE_ENV_FILE")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config/ai-demos/.env");
        var ct = TestContext.Current.CancellationToken;
        var lines = new List<string>();
        var log = new { WriteLine = (Action<string>)(l => { lines.Add(l); TestContext.Current.TestOutputHelper?.WriteLine(l); }) };

        await using var sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2025-latest").Build();
        await sql.StartAsync(ct);
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development"); // demo API keys
            foreach (var (key, value) in SharedEnv.Resolve(SharedEnv.ReadEnvFile(envFile))) b.UseSetting(key, value);
            b.UseSetting("Dataverse:AllowAppIdentity", "true"); // no user sign-in here: read and write as the app user
            b.UseSetting("ConnectionStrings:Gateway", sql.GetConnectionString());
        });
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Agent);
        await using var mcp = await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp }, http), cancellationToken: ct);

        var latencies = new Dictionary<string, List<double>>();
        async Task<JsonElement> Call(string label, string tool, object args)
        {
            var started = Stopwatch.GetTimestamp();
            var r = await mcp.CallAsync(tool, args);
            (latencies.TryGetValue(label, out var l) ? l : latencies[label] = []).Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Assert.False(r.IsError, $"{tool} {JsonSerializer.Serialize(args)}: {r.Raw}");
            return r.Json;
        }

        foreach (var (crm, query) in new[] { ("d365", "Janssens"), ("sf", "Lambert") })
        {
            var customers = (await Call($"{crm} find_customer", "find_customer", new { query })).GetProperty("customers").EnumerateArray()
                .Where(c => c.GetProperty("crm").GetString() == crm).ToList();
            var customer = Assert.Single(customers);
            Assert.Contains("•", customer.GetProperty("phone").GetString()); // masked for an agent
            var customerId = customer.GetProperty("id").GetString()!;

            var cases = (await Call($"{crm} list_open_cases", "list_open_cases", new { customerId })).GetProperty("cases").EnumerateArray().ToList();
            Assert.NotEmpty(cases);
            var caseId = cases[0].GetProperty("id").GetString()!;
            var detail = await Call($"{crm} get_case", "get_case", new { caseId });
            Assert.NotEmpty(detail.GetProperty("activities").EnumerateArray());
            log.WriteLine($"{crm}: {customer.GetProperty("name")} · {cases.Count} open · {cases[0].GetProperty("number")} · {detail.GetProperty("activities").GetArrayLength()} activities");

            for (var i = 0; i < 19; i++) // 20 samples per read tool
            {
                await Call($"{crm} find_customer", "find_customer", new { query });
                await Call($"{crm} list_open_cases", "list_open_cases", new { customerId });
                await Call($"{crm} get_case", "get_case", new { caseId });
            }

            // One note and one follow-up, approved by the proposer, written to the live CRM.
            var stamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm");
            var note = await Call($"{crm} propose_note", "propose_note", new { caseId, text = $"Smoke test {stamp}: replacement part ordered." });
            var followUp = await Call($"{crm} propose_follow_up", "propose_follow_up",
                new { caseId, subject = $"Smoke test {stamp}: call the customer", dueOn = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd") });
            foreach (var proposal in new[] { note, followUp })
            {
                var id = proposal.GetProperty("action_id").GetGuid();
                await using var scope = factory.Services.CreateAsyncScope();
                var problem = await scope.ServiceProvider.GetRequiredService<PendingActionService>().ApproveAsync(id, Lien, ct);
                Assert.Null(problem);
            }
            var after = await Call($"{crm} get_case", "get_case", new { caseId });
            Assert.Contains(after.GetProperty("activities").EnumerateArray(),
                a => a.GetProperty("body").GetProperty("untrusted_content").GetString()!.Contains($"Smoke test {stamp}: replacement part ordered."));
            log.WriteLine($"{crm}: note and follow-up approved and written; the note reads back through get_case");
        }

        log.WriteLine("p95 (ms, in-process HTTP + CRM round trips):");
        foreach (var (label, values) in latencies.Where(kv => kv.Value.Count >= 10).OrderBy(kv => kv.Key))
        {
            var sorted = values.Order().ToList();
            log.WriteLine($"  {label,-22} p50 {sorted[sorted.Count / 2],6:0}  p95 {sorted[(int)Math.Ceiling(sorted.Count * 0.95) - 1],6:0}  n={sorted.Count}");
        }
        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "crm-mcp-gateway-live-smoke.txt"), lines); // for the report
    }
}
