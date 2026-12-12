// Run from the repository root with the local Compose stack running.
#:package ModelContextProtocol

using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
{
    Endpoint = new Uri("http://localhost:8300/mcp"),
    TransportMode = HttpTransportMode.StreamableHttp,
    AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer demo-agent-lien" },
}));

async Task<JsonNode> Call(string tool, Dictionary<string, object?> args)
{
    var result = await client.CallToolAsync(tool, args);
    var text = ((TextContentBlock)result.Content.Single()).Text;
    if (result.IsError == true) throw new InvalidOperationException($"{tool}: {text}");
    return JsonNode.Parse(text)!;
}

var search = await Call("find_customer", new() { ["query"] = "Janssens" });
var jan = search["customers"]!.AsArray().Single(c => (string?)c!["name"] == "Jan Janssens")!;
Console.WriteLine($"find_customer    {jan["name"]}   {jan["city"]}   {jan["phone"]}");

var cases = await Call("list_open_cases", new() { ["customerId"] = (string)jan["id"]! });
var open = cases["cases"]!.AsArray();
foreach (var item in open)
    Console.WriteLine($"list_open_cases  {item!["number"]}   {item["category"]}   {item["status"]}");

var repair = open.Single(c => (string?)c!["number"] == "CAS-01042")!;
var caseId = (string)repair["id"]!;
async Task<JsonNode> ReadCase() => await Call("get_case", new() { ["caseId"] = caseId });

var before = await ReadCase();
Console.WriteLine($"get_case         {before["case"]!["number"]}   {before["case"]!["title"]}");
const string note = "Fan motor received. Call Jan to book the repair.";
var proposal = await Call("propose_note", new() { ["caseId"] = caseId, ["text"] = note });
Console.WriteLine($"propose_note     {proposal["status"]}");
Console.WriteLine(proposal["preview"]!["text"]);
Console.WriteLine(proposal["approval_url"]);
Console.WriteLine("Review with demo-agent-lien, then press Enter to read the case again.");
Console.ReadLine();

var after = await ReadCase();
var latest = after["activities"]![0]!;
Console.WriteLine($"get_case         {after["case"]!["number"]}   {latest["kind"]}   {latest["created_on"]}");
Console.WriteLine(latest["body"]!["untrusted_content"]);
