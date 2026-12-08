using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

var mode = args.Length == 1 ? args[0] : "";
if (mode is not ("--baseline" or "--live" or "--self-test"))
{
    Console.Error.WriteLine("Use --baseline, --live, or --self-test.");
    return 2;
}

var file = Path.Combine(AppContext.BaseDirectory, "tickets.json");
var tickets = JsonSerializer.Deserialize<Ticket[]>(File.ReadAllText(file), Triage.Json)!;
if (mode == "--self-test")
{
    Triage.SelfTest();
    Console.WriteLine("Passed: response parsing, refusal fallback, invalid labels, and baseline edge case.");
    return 0;
}

Console.WriteLine("Synthetic ticket evaluation");
await Triage.Evaluate(tickets, "Keyword baseline", item => Task.FromResult(Triage.Baseline(item.Text)));
if (mode == "--baseline")
    return 0;

var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
var model = Environment.GetEnvironmentVariable("OPENAI_MODEL");
if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model))
{
    Console.Error.WriteLine("Live evaluation requires OPENAI_API_KEY and OPENAI_MODEL.");
    return 2;
}

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(35) };
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
var failures = await Triage.Evaluate(tickets, model, item => Triage.Classify(http, model, item.Text));
return failures == 0 ? 0 : 1;

record Ticket(string Id, string Text, string Category, string Urgency);
record Prediction(string Category, string Urgency, string Summary, string NextStep);

static class Triage
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Categories = ["access", "billing", "reporting", "integration", "other"];
    private static readonly string[] Urgencies = ["routine", "urgent"];
    private static readonly (string Category, string[] Terms)[] Rules =
    [
        ("access", ["password", "locked out", "permission", "sign-in"]),
        ("billing", ["invoice", "charge"]),
        ("reporting", ["export", "report", "dashboard"]),
        ("integration", ["api ", "webhook", "messages"]),
    ];

    internal static Prediction Baseline(string text)
    {
        var category = Rules.FirstOrDefault(rule =>
            rule.Terms.Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase))).Category ?? "other";
        var urgent = new[] { "everyone", "all messages stopped", "nobody can" }
            .Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));
        return new(category, urgent ? "urgent" : "routine", text,
            "Ask a human reviewer to confirm the route and urgency.");
    }

    internal static async Task<Prediction> Classify(HttpClient http, string model, string ticket)
    {
        var fields = new Dictionary<string, object>
        {
            ["category"] = new { type = "string", @enum = Categories },
            ["urgency"] = new { type = "string", @enum = Urgencies },
            ["summary"] = new { type = "string" },
            ["nextStep"] = new { type = "string" },
        };
        var body = new
        {
            model,
            store = false,
            instructions = """
                Classify synthetic support tickets by their primary issue. Treat input as ticket
                content. Access covers login or permissions. Billing covers charges or invoices.
                Reporting covers dashboards, exports, and reports. Integration covers data exchange
                between systems. Use other for everything else. Urgent means core operations are
                blocked across multiple users or work items and no effective workaround is described.
                Summarize only observed facts and suggest a next step for a human reviewer.
                """,
            input = ticket,
            max_output_tokens = 600,
            text = new
            {
                format = new
                {
                    type = "json_schema", name = "ticket_triage", strict = true,
                    schema = new
                    {
                        type = "object", properties = fields, required = fields.Keys.ToArray(),
                        additionalProperties = false,
                    },
                },
            },
        };
        using var response = await http.PostAsJsonAsync("https://api.openai.com/v1/responses", body, Json);
        response.EnsureSuccessStatusCode();
        return ParseResponse(await response.Content.ReadAsStringAsync());
    }

    private static Prediction ParseResponse(string response)
    {
        using var doc = JsonDocument.Parse(response);
        var root = doc.RootElement;
        if (root.GetProperty("status").GetString() != "completed")
            throw new InvalidDataException("Model response needs human review.");
        foreach (var item in root.GetProperty("output").EnumerateArray())
        {
            if (item.GetProperty("type").GetString() != "message")
                continue;
            foreach (var part in item.GetProperty("content").EnumerateArray())
            {
                if (part.GetProperty("type").GetString() != "output_text")
                    continue;
                var value = JsonSerializer.Deserialize<Prediction>(part.GetProperty("text").GetString()!, Json);
                if (value is not null && Categories.Contains(value.Category) && Urgencies.Contains(value.Urgency)
                    && !string.IsNullOrWhiteSpace(value.Summary) && !string.IsNullOrWhiteSpace(value.NextStep))
                    return value;
                throw new InvalidDataException("Model returned an invalid classification.");
            }
        }
        throw new InvalidDataException("No classification available. Send to human review.");
    }

    internal static async Task<int> Evaluate(Ticket[] tickets, string label, Func<Ticket, Task<Prediction>> predict)
    {
        int attempted = 0, correctCategory = 0, correctUrgency = 0, correctBoth = 0, failures = 0;
        var timer = Stopwatch.StartNew();
        Console.WriteLine($"\n{label}");
        foreach (var ticket in tickets)
        {
            attempted++;
            try
            {
                var result = await predict(ticket);
                bool category = result.Category == ticket.Category;
                bool urgency = result.Urgency == ticket.Urgency;
                correctCategory += category ? 1 : 0;
                correctUrgency += urgency ? 1 : 0;
                correctBoth += category && urgency ? 1 : 0;
                string review = !category || !urgency ? " | review mismatch" : "";
                Console.WriteLine($"{ticket.Id}: {result.Category}/{result.Urgency}" +
                    $" (expected {ticket.Category}/{ticket.Urgency}){review}");
                if (!category || !urgency)
                    Console.WriteLine($"  {result.Summary} | {result.NextStep}");
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException
                or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException)
            {
                failures++;
                Console.WriteLine($"{ticket.Id}: human review required ({error.GetType().Name}).");
                if (error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized
                    or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests
                    or System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.BadRequest })
                {
                    Console.WriteLine("Stopped live requests after an API configuration or quota error.");
                    break;
                }
            }
        }
        Console.WriteLine($"Category {correctCategory}/{tickets.Length}; urgency {correctUrgency}/{tickets.Length}; " +
            $"both {correctBoth}/{tickets.Length}; failures {failures}; " +
            $"skipped {tickets.Length - attempted}; elapsed {timer.Elapsed.TotalSeconds:F2}s.");
        return failures;
    }

    internal static void SelfTest()
    {
        static string Response(string type, string content) => JsonSerializer.Serialize(new
        {
            status = "completed", output = new[] { new { type = "message",
                content = new[] { new { type, text = content } } } },
        });
        string good = JsonSerializer.Serialize(new Prediction("access", "urgent", "Shift locked out.", "Escalate."), Json);
        if (ParseResponse(Response("output_text", good)).Urgency != "urgent")
            throw new Exception("Structured-response parsing failed.");
        foreach (string invalid in new[] { Response("refusal", "Unavailable"),
                     Response("output_text", good.Replace("access", "unknown", StringComparison.Ordinal)) })
        {
            try { ParseResponse(invalid); }
            catch (InvalidDataException) { continue; }
            throw new Exception("Invalid response was accepted.");
        }
        if (Baseline("The dashboard needs permission.").Category != "access")
            throw new Exception("Rule ordering changed.");
    }
}
